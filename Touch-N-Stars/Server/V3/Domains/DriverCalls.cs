using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using NINA.Equipment.Interfaces;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>Calls to a driver that should return at once, but may hang. The client gets its answer in any case.</summary>
/// <param name="who">Whom the client gets to know as not responding.</param>
internal sealed class DriverCalls(Action<string> logWarning, TimeProvider time = null, string who = "The driver")
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly Dictionary<string, Task> hanging = new();

    public Task<CommandResult> RunAsync(string topic, Func<CommandResult> call) => RunAsync(topic, () => Task.FromResult(call()));

    /// <param name="urgent">A stop: also goes to a driver that has not returned from the last call.</param>
    /// <param name="limit">For what may take longer than <see cref="Limit"/>.</param>
    public async Task<CommandResult> RunAsync(string topic, Func<Task<CommandResult>> call, bool urgent = false, TimeSpan? limit = null)
    {
        lock (hanging)
        {
            // Every further call would only take another thread
            if (!urgent && hanging.TryGetValue(topic, out Task last) && !last.IsCompleted) return NotResponding(topic);
        }

        Task<CommandResult> running = Task.Run(() => Guarded(topic, call));
        if (await Task.WhenAny(running, Task.Delay(limit ?? Limit, time)).ConfigureAwait(false) == running) return await running.ConfigureAwait(false);
        lock (hanging) hanging[topic] = running;
        logWarning($"v3: the driver of the {topic} does not respond");
        return NotResponding(topic);
    }

    private async Task<CommandResult> Guarded(string topic, Func<Task<CommandResult>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Exception cause = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            logWarning($"v3: a call to the {topic} failed: {cause}");
            return CommandResult.Failed(500, $"{topic}.failed", cause.Message);
        }
    }

    private CommandResult NotResponding(string topic) =>
        CommandResult.Failed(500, $"{topic}.notResponding", $"{who} does not respond");
}

/// <summary>What only some drivers have, most of them of PINS. NINA has no interface for it, so it goes by the names.</summary>
/// <param name="refuseChange">Why a device must not be changed at this moment, by topic; null if it may.</param>
internal sealed class DriverExtras(DriverCalls drivers, Jobs jobs, Func<string, CommandResult> refuseChange)
{
    private sealed record Names(string[] ReadOnly, string[] Writable);

    /// <summary>USB limit and readout modes have commands of their own, which also write the profile.</summary>
    private static readonly Names Camera = new(
        ["HasLowNoiseMode", "HasHighFullwell", "CanSetLEDLights", "MinBadPixelCorrectionThreshold", "MaxBadPixelCorrectionThreshold", "MaxFanSpeed", "MaxDewHeaterStrength"],
        ["BinAverageEnabled", "LowNoiseMode", "HighFullwellMode", "BadPixelCorrection", "BadPixelCorrectionThreshold", "LEDLights", "FanSpeed", "TargetDewHeaterStrength"]);

    /// <summary>These have nothing to do with the work of the device, so also while it works.</summary>
    private static readonly string[] AtAnyTime = ["LEDLights", "FanSpeed", "TargetDewHeaterStrength"];

    /// <summary>Those the app shows. Not simply all: writing <c>Position</c> would move the device.</summary>
    private static readonly Dictionary<string, Names> Settings = new()
    {
        ["focuser"] = new(
            ["StepSize", "MaxStep", "BoardTemperature", "DcPower", "HeatingPower", "IsStalled", "HasMotorSpeedControl", "MotorSpeeds", "USBCapacities"],
            ["FocuserAlias", "BeepOnMove", "BeepOnStartup", "StallDetection", "Heating", "HeatingTemperature", "MotorSpeed", "USBCapacity"]),
        ["filterwheel"] = new(
            ["BoardTemperature", "Counter", "State", "States", "Speeds", "HasTurboMode"],
            ["FilterWheelAlias", "Speed", "TurboMode", "Autorun"]),
        ["rotator"] = new([], ["Backlash"]),
        ["flatdevice"] = new(["CurrentPositionAngle"], ["HeaterPower", "OpenPositionAngle", "ClosePositionAngle"]),
        ["camera"] = Camera,
        ["guidecamera"] = Camera
    };

    /// <summary>What a driver would only cut off or refuse without a word.</summary>
    private static readonly Dictionary<string, (double Minimum, double Maximum)> Limits = new()
    {
        ["HeaterPower"] = (0, 3),
        ["OpenPositionAngle"] = (0, 360),
        ["ClosePositionAngle"] = (0, 360)
    };

    public static bool HasSettings(string topic) => Settings.ContainsKey(topic);

    public Task<CommandResult> ReadAsync(string topic, Func<IDevice> connected) => drivers.RunAsync(topic, () =>
    {
        if (connected() is not { } device) return Devices.NotConnected(topic);
        var values = new Dictionary<string, object>();
        foreach (string name in Settings[topic].ReadOnly.Concat(Settings[topic].Writable))
        {
            if (device.GetType().GetProperty(name) is not { CanRead: true } property) continue;
            try
            {
                values[name] = property.GetValue(device);
            }
            catch (TargetInvocationException)
            {
                // Left out like one the driver does not have
            }
        }
        return new CommandResult(200, values);
    });

    public Task<CommandResult> WriteAsync(string topic, Func<IDevice> connected, string name, JsonElement value) => drivers.RunAsync(topic, async () =>
    {
        if (!Settings[topic].Writable.Contains(name))
        {
            return CommandResult.Failed(404, $"{topic}.noSuchSetting", $"There is no setting \"{name}\"");
        }
        if (connected() is not { } device) return Devices.NotConnected(topic);
        if (device.GetType().GetProperty(name) is not { CanWrite: true } property) return NotSupported(topic, name);
        object converted;
        try
        {
            converted = value.Deserialize(property.PropertyType);
        }
        catch (JsonException)
        {
            return CommandResult.Failed(400, "request.invalid", $"{name} takes a value of the type {property.PropertyType.Name}");
        }
        if (converted == null) return CommandResult.Failed(400, "request.invalid", $"{name} needs a value");
        if (Limits.TryGetValue(name, out var limits) && Convert.ToDouble(converted) is var size && !(size >= limits.Minimum && size <= limits.Maximum))
        {
            return CommandResult.Failed(400, "request.invalid", $"{name} has to be from {limits.Minimum} to {limits.Maximum}");
        }
        if (!AtAnyTime.Contains(name)) return await Alone(topic, "setSetting", () => property.SetValue(device, converted)).ConfigureAwait(false);
        property.SetValue(device, converted);
        return Devices.Done;
    });

    /// <param name="whileMoving">Whether the driver may be asked for it while it works on something else.</param>
    public Task<CommandResult> ExecuteAsync(string topic, Func<IDevice> connected, string method, bool whileMoving = false) => drivers.RunAsync(topic, async () =>
    {
        if (connected() is not { } device) return Devices.NotConnected(topic);
        if (device.GetType().GetMethod(method, Type.EmptyTypes) is not { } command) return NotSupported(topic, method);
        if (!whileMoving) return await Alone(topic, JsonNamingPolicy.CamelCase.ConvertName(method), () => command.Invoke(device, null)).ConfigureAwait(false);
        command.Invoke(device, null);
        return Devices.Done;
    });

    /// <summary>Neither during a move or an autofocus nor the other way round.</summary>
    private Task<CommandResult> Alone(string topic, string command, Action call) => jobs.HoldAsync($"{topic}.{command}", topic, () =>
    {
        if (refuseChange(topic) is { } refusal) return Task.FromResult(refusal);
        call();
        return Task.FromResult(Devices.Done);
    });

    private static CommandResult NotSupported(string topic, string name) =>
        CommandResult.Failed(501, $"{topic}.notSupported", $"The driver has no {name}");
}
