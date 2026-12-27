using System;
using System.Threading.Tasks;
using NINA.Core.Model;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>What the commands of all devices need.</summary>
internal static class Devices
{
    public static readonly CommandResult Done = new(200, new { });

    public static CommandResult NotConnected(string topic) => CommandResult.Failed(409, $"{topic}.notConnected", "The device is not connected");

    public static CommandResult NotSupported(string topic, string what) =>
        CommandResult.Failed(501, $"{topic}.notSupported", $"The device cannot {what}");

    /// <summary>NINA stumbles over a device that is disconnected while it moves, with an error that says nothing.</summary>
    public static async Task<T> WhileConnected<T>(string topic, Func<bool> isConnected, Func<Task<T>> work)
    {
        try
        {
            return await work().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or JobFailedException) && !isConnected())
        {
            throw ConnectionLost(topic);
        }
    }

    public static JobFailedException ConnectionLost(string topic) => new($"{topic}.notConnected", "The connection to the device was lost");

    /// <summary>Shows what a job does in the status bar of NINA, as if it had been started there.</summary>
    public static IProgress<ApplicationStatus> Progress(Mediators nina) => new Progress<ApplicationStatus>(status =>
    {
        status.Source = Source;
        nina.ApplicationStatus?.StatusUpdate(status);
    });

    private const string Source = "Touch 'N' Stars";

    /// <summary>
    /// The same for work that NINA may end without taking its last line back: what it does when it is canceled. After
    /// <see cref="Dispose"/> nothing is shown any more, also not what comes late.
    /// </summary>
    public sealed class StatusLine(Mediators nina) : IProgress<ApplicationStatus>, IDisposable
    {
        private readonly object order = new();
        private bool isOver;

        public void Report(ApplicationStatus status) => Show(status, isLast: false);

        public void Dispose() => Show(new ApplicationStatus { Status = "" }, isLast: true);

        private void Show(ApplicationStatus status, bool isLast)
        {
            lock (order)
            {
                if (isOver) return;
                isOver = isLast;
                status.Source = Source;
                nina.ApplicationStatus?.StatusUpdate(status);
            }
        }
    }
}

/// <summary>
/// Who works with the devices outside of the jobs. A running sequence does not count: it may be waiting for the user, who
/// focuses by hand meanwhile.
/// </summary>
/// <param name="busyReason">Why the plugin itself uses a device, null if it does not.</param>
/// <param name="isFocusing">Whether an autofocus runs, whoever started it.</param>
internal sealed class OtherUsers(Func<RigDevices, string> busyReason, Func<bool> isFocusing)
{
    /// <summary>The answer to a command that would disturb them, null if it may start.</summary>
    public CommandResult Refuse(string topic, RigDevices devices) => Reason(devices) is { } reason ? Jobs.Busy(topic, reason) : null;

    /// <summary>The same for a job that had to wait before it could begin.</summary>
    public void ThrowIfBusy(string topic, RigDevices devices)
    {
        if (Reason(devices) is { } reason) throw new JobFailedException($"{topic}.busy", reason);
    }

    /// <remarks>The guide camera is the one device an autofocus has nothing to do with.</remarks>
    private string Reason(RigDevices devices) => devices != RigDevices.GuideCamera && isFocusing() ? "An autofocus is running" : busyReason(devices);
}
