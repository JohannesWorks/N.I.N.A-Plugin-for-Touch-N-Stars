using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>Searching, connecting and disconnecting the devices, by topic. Every device on its own, so all at once if wanted.</summary>
internal sealed class Connections(IReadOnlyDictionary<string, IDeviceConnection> devices, Jobs jobs, INinaLog log, TimeProvider time = null)
{
    /// <summary>The mount may ask the user something before it is connected; PINS answers itself after 5 minutes.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromMinutes(6);
    public static readonly TimeSpan OtherTimeout = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan CancelInterval = TimeSpan.FromMilliseconds(250);
    private const int ReasonAttempts = 4;

    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly ConnectErrors errors = new(log);

    public bool Has(string topic) => devices.ContainsKey(topic);

    public DeviceList List(string topic) => new(devices[topic].Devices);

    /// <param name="id">Null for the device NINA has chosen, usually that of the profile.</param>
    public CommandResult Connect(string topic, string id)
    {
        IDeviceConnection device = devices[topic];
        return jobs.Start(Plan(topic, "connect", ConnectTimeout, job => ConnectAsync(topic, device, job)), () =>
        {
            // NINA would disconnect it first
            if (device.IsConnected) return AlreadyConnected(topic);
            if ((id ?? device.SelectedId) is null or "No_Device" or "No_Guider")
            {
                return CommandResult.Failed(409, $"{topic}.noDeviceChosen", "There is no device to connect to");
            }
            if (id != null && !device.Select(id))
            {
                return CommandResult.Failed(409, $"{topic}.noSuchDevice", $"\"{id}\" is not in the list of devices");
            }
            return null;
        });
    }

    /// <summary>Also without a connection: after a lost one NINA keeps the device until it is disconnected.</summary>
    public CommandResult Disconnect(string topic) => jobs.Start(Plan(topic, "disconnect", OtherTimeout, async _ =>
    {
        await devices[topic].DisconnectAsync().ConfigureAwait(false);
        return null;
    }) with { CanCancel = false });

    /// <summary>Searches for devices again. NINA forgets which one it is connected to, hence not while it is.</summary>
    public CommandResult Rescan(string topic) => jobs.Start(Plan(topic, "rescan", OtherTimeout, async _ =>
    {
        await devices[topic].RescanAsync().ConfigureAwait(false);
        return null;
    }) with { CanCancel = false }, () => devices[topic].IsConnected ? AlreadyConnected(topic) : null);

    // Not the device itself: a move that hangs must not keep anybody from disconnecting
    private static JobPlan Plan(string topic, string command, TimeSpan timeout, Func<JobContext, Task<object>> work) =>
        new($"{topic}.{command}", [$"{topic}.connection"], work) { Timeout = timeout };

    private static CommandResult AlreadyConnected(string topic) =>
        CommandResult.Failed(409, $"{topic}.alreadyConnected", "The device is connected; disconnect it first");

    private async Task<object> ConnectAsync(string topic, IDeviceConnection device, JobContext job)
    {
        using ConnectErrors.Watch watch = errors.Listen(device.LogFiles);
        // On a thread of its own: many drivers do not return before they are connected
        Task<bool> connecting = Task.Run(device.ConnectAsync);
        await CancelWithJob(device, connecting, job.Token).ConfigureAwait(false);

        string failure = null;
        try
        {
            if (await connecting.ConfigureAwait(false)) return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failure = ex.Message;
        }
        job.Token.ThrowIfCancellationRequested();
        throw new JobFailedException($"{topic}.connectFailed",
            failure ?? await ReasonAsync(watch).ConfigureAwait(false) ?? "NINA could not connect the device and gave no reason");
    }

    /// <summary>
    /// Again and again until NINA returns: it only listens while it waits for the driver, so a cancellation during the
    /// search before that would get lost.
    /// </summary>
    private async Task CancelWithJob(IDeviceConnection device, Task connecting, CancellationToken token)
    {
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using CancellationTokenRegistration registration = token.Register(canceled.SetResult);
        await Task.WhenAny(connecting, canceled.Task).ConfigureAwait(false);
        while (!connecting.IsCompleted)
        {
            try
            {
                device.CancelConnect();
            }
            catch (ObjectDisposedException)
            {
                // Between two of its attempts
            }
            await Task.WhenAny(connecting, Task.Delay(CancelInterval, time)).ConfigureAwait(false);
        }
    }

    /// <summary>The log is written a moment later.</summary>
    private async Task<string> ReasonAsync(ConnectErrors.Watch watch)
    {
        for (int attempt = 1; ; attempt++)
        {
            // What the driver said only counts if NINA has nothing to say about the device itself
            string reason = attempt < ReasonAttempts ? watch.OwnReason : watch.Reason;
            if (reason != null || attempt == ReasonAttempts) return reason;
            await Task.Delay(CancelInterval, time).ConfigureAwait(false);
        }
    }
}
