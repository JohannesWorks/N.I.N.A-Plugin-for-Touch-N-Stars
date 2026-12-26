#region "copyright"

/*
    Copyright © 2025 Christian Palm (christian@palm-family.de)
    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/.
*/

#endregion "copyright"

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NINA.Core.Model;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <param name="Done">How much of the way is done, 0 to 1.</param>
internal sealed record TemperatureProgress([property: JsonPropertyName("done")] double Done);

/// <summary>
/// Cooling and the settings of a camera, the main one or the guide camera of PINS. The checks follow those of the ninaAPI
/// by Christian Palm.
/// </summary>
internal sealed class CameraCommands(
    string topic, RigDevices device, ICameraMediator camera, CameraBlock block, Mediators nina, Jobs jobs, DriverCalls drivers, OtherUsers others)
{
    /// <summary>
    /// The camera may never get there. NINA itself gives up only when the cooler is at its limit and the temperature has
    /// hardly changed for 2 minutes.
    /// </summary>
    private static readonly TimeSpan CoolTimeout = TimeSpan.FromHours(1);

    /// <summary>A ramp notices at once that it was canceled, unless the driver hangs.</summary>
    private static readonly TimeSpan RampEnds = TimeSpan.FromSeconds(5);

    /// <summary>NINA changes the target in steps of this length, and never gets to the end of one that was cut off.</summary>
    private const double RampStepSeconds = 15;

    /// <summary>A driver of INDI takes the binning first and reports it a moment later.</summary>
    private static readonly TimeSpan BinningTakes = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan LookInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>The ramps started here, by topic. They go on when the web server restarts and would work against a new one.</summary>
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> Ramps = new();

    private readonly string coolJob = $"{topic}.cool";
    private readonly string warmJob = $"{topic}.warm";

    private CameraInfo Info => camera.GetInfo();

    private bool IsConnected => Info?.Connected == true;

    /// <summary>Whether NINA cools or warms at this moment, whoever has started it.</summary>
    private static bool IsTemperatureChanging(ICameraMediator camera) => NinaViewModel.Value<bool>(camera, "TempChangeRunning");

    /// <summary>As long as asked for, or a little longer.</summary>
    internal static TimeSpan RampTime(double minutes) => TimeSpan.FromSeconds(Math.Ceiling(minutes * 60 / RampStepSeconds) * RampStepSeconds);

    // Cooling and warming

    /// <param name="minutes">Null for the time set in NINA.</param>
    public CommandResult Cool(double temperature, double? minutes) => ChangeTemperature(coolJob, minutes, "CoolingDuration",
        (duration, progress, token) => camera.CoolCamera(temperature, duration, progress, token), $"The camera did not get to {temperature} °C");

    public CommandResult Warm(double? minutes) => ChangeTemperature(warmJob, minutes, "WarmingDuration",
        (duration, progress, token) => camera.WarmCamera(duration, progress, token), "The camera could not be warmed");

    private CommandResult ChangeTemperature(string type, double? minutes, string setting,
        Func<TimeSpan, IProgress<ApplicationStatus>, CancellationToken, Task<bool>> ramp, string failure)
    {
        // NINA has minus one for "not set"
        TimeSpan duration = RampTime(minutes ?? Math.Max(0, NinaViewModel.Value<double>(camera, setting)));
        return jobs.Start(new JobPlan(type, [$"{topic}.temperature"], job => RampAsync(job, token => ramp(duration, Progress(job), token), failure))
        {
            Timeout = duration + CoolTimeout,
            // Canceled, NINA would set the target to the present temperature; the camera is to keep the one that was wanted
            GoesOnAfterTimeout = true,
            // NINA sets the target to the present temperature when a ramp is canceled: the next one has to come after that
            Replaces = [coolJob, warmJob]
        }, () => !IsConnected ? Devices.NotConnected(topic)
            : Info.CanSetTemperature ? null : Devices.NotSupported(topic, "change its temperature"));
    }

    private async Task<object> RampAsync(JobContext job, Func<CancellationToken, Task<bool>> ramp, string failure)
    {
        if (!await EndRampAsync(topic, camera, job.Token).ConfigureAwait(false))
        {
            throw new JobFailedException($"{topic}.busy", "Something else in NINA, such as a sequence, is changing the temperature");
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(job.Token);
        Ramps[topic] = cancellation;
        try
        {
            if (await Devices.WhileConnected(topic, () => IsConnected, () => ramp(cancellation.Token)).ConfigureAwait(false)) return null;
        }
        finally
        {
            Ramps.TryRemove(new KeyValuePair<string, CancellationTokenSource>(topic, cancellation));
        }
        throw new JobFailedException($"{topic}.notReached", failure);
    }

    private IProgress<ApplicationStatus> Progress(JobContext job)
    {
        IProgress<ApplicationStatus> shown = Devices.Progress(nina);
        return new Progress<ApplicationStatus>(status =>
        {
            shown.Report(status);
            // At the end NINA counts the seconds until it switches the cooler off
            if (status.ProgressType == ApplicationStatus.StatusProgressType.Percent && status.Progress is >= 0 and <= 1)
            {
                job.Report(new TemperatureProgress(Math.Round(status.Progress, 3)));
            }
        });
    }

    /// <summary>Ends cooling and warming at the present temperature. The cooler stays on.</summary>
    public Task<CommandResult> StopTemperatureChangeAsync()
    {
        jobs.CancelTypes(coolJob, warmJob);
        return drivers.RunAsync(topic, async () =>
        {
            if (!IsConnected) return Devices.NotConnected(topic);
            return await EndRampAsync(topic, camera, CancellationToken.None).ConfigureAwait(false)
                ? Devices.Done
                : Jobs.Busy(topic, "Something else in NINA, such as a sequence, goes on changing the temperature");
        }, urgent: true);
    }

    /// <summary>Ends one that was started here or with the buttons of NINA. Nobody can stop that of a sequence.</summary>
    /// <returns>Whether the temperature is left alone now.</returns>
    internal static async Task<bool> EndRampAsync(string topic, ICameraMediator camera, CancellationToken token)
    {
        if (!IsTemperatureChanging(camera)) return true;
        if (Ramps.TryGetValue(topic, out CancellationTokenSource ours))
        {
            try
            {
                _ = ours.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // Just ended
            }
        }
        NinaViewModel.Execute(camera, "CancelCoolCamCommand");
        for (int looks = (int)(RampEnds / LookInterval); looks > 0 && IsTemperatureChanging(camera); looks--)
        {
            await Task.Delay(LookInterval, token).ConfigureAwait(false);
        }
        return !IsTemperatureChanging(camera);
    }

    // Settings

    /// <summary>Why the camera must not be changed at this moment, null if it may.</summary>
    public CommandResult RefuseChange() =>
        IsConnected ? block.Check() ?? others.Refuse(topic, device) : Devices.NotConnected(topic);

    public Task<CommandResult> SetDewHeaterAsync(bool enabled) => drivers.RunAsync(topic, () =>
    {
        if (!IsConnected) return Devices.NotConnected(topic);
        if (!Info.HasDewHeater) return Devices.NotSupported(topic, "heat against dew");
        camera.SetDewHeater(enabled);
        return Devices.Done;
    });

    public Task<CommandResult> SetUsbLimitAsync(int limit) => drivers.RunAsync(topic, () =>
    {
        if (!IsConnected) return Devices.NotConnected(topic);
        CameraInfo info = Info;
        if (!info.CanSetUSBLimit) return Devices.NotSupported(topic, "limit the USB traffic");
        if (limit < info.USBLimitMin || limit > info.USBLimitMax)
        {
            return OutOfRange($"The USB limit is from {info.USBLimitMin} to {info.USBLimitMax}");
        }
        camera.SetUSBLimit(limit);
        return Devices.Done;
    });

    public Task<CommandResult> SetBinningAsync(short x, short y) => ChangeAsync("binning", async () =>
    {
        if (Info.BinningModes?.Any(mode => mode.X == x && mode.Y == y) != true) return OutOfRange($"The camera has no binning {x}x{y}");
        camera.SetBinning(x, y);
        if (camera.GetDevice() is not ICamera driver) return Devices.NotConnected(topic);
        for (int looks = (int)(BinningTakes / LookInterval); looks > 0 && (driver.BinX != x || driver.BinY != y); looks--)
        {
            await Task.Delay(LookInterval).ConfigureAwait(false);
        }
        // NINA reads it only once, right after setting it
        CameraInfo info = Info;
        info.BinX = driver.BinX;
        info.BinY = driver.BinY;
        return info.BinX == x && info.BinY == y
            ? Devices.Done
            : CommandResult.Failed(500, $"{topic}.failed", $"The driver stays at binning {info.BinX}x{info.BinY}");
    });

    public Task<CommandResult> SetReadoutModeAsync(int mode) => SetReadoutAsync(mode, camera.SetReadoutMode);

    public Task<CommandResult> SetReadoutModeForImagesAsync(int mode) => SetReadoutAsync(mode, camera.SetReadoutModeForNormalImages);

    /// <summary>The mediator has nothing for it. The camera of the view model also writes it into the profile, as NINA does.</summary>
    public Task<CommandResult> SetReadoutModeForSnapshotsAsync(int mode) => SetReadoutAsync(mode, value =>
    {
        NinaViewModel.Property<ICamera>(camera, "Cam").ReadoutModeForSnapImages = value;
        Info.ReadoutModeForSnapImages = value;
    });

    private Task<CommandResult> SetReadoutAsync(int mode, Action<short> set) => ChangeAsync("readout", () =>
    {
        int modes = Info.ReadoutModes?.Count() ?? 0;
        if (mode >= modes) return Task.FromResult(OutOfRange($"The camera has {modes} readout modes"));
        set((short)mode);
        return Task.FromResult(Devices.Done);
    });

    /// <summary>For what would spoil a picture that is being taken.</summary>
    private Task<CommandResult> ChangeAsync(string command, Func<Task<CommandResult>> change) => drivers.RunAsync(topic,
        () => jobs.HoldAsync($"{topic}.{command}", topic, async () => RefuseChange() ?? await change().ConfigureAwait(false)));

    private CommandResult OutOfRange(string message) => CommandResult.Failed(409, $"{topic}.outOfRange", message);
}
