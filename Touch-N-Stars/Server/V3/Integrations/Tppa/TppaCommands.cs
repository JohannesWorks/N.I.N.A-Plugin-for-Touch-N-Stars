using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NINA.Equipment.Equipment.MyTelescope;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3.Integrations.Tppa;

/// <summary>
/// The content of the start message. TPPA looks for these names and exactly these types; null leaves what an earlier
/// message or the user has set in its window.
/// </summary>
internal sealed record TppaSettings
{
    public bool ManualMode { get; init; }
    public bool StartFromCurrentPosition { get; init; }
    public bool? EastDirection { get; init; }
    public double? ExposureTime { get; init; }
    public int? Gain { get; init; }
    public short? Binning { get; init; }

    /// <summary>The name; TPPA ignores one it does not know.</summary>
    public string Filter { get; init; }
}

/// <summary>Starting, stopping and pausing the alignment. The commands go to TPPA's window in NINA, as if it had been used there.</summary>
internal sealed class TppaCommands(
    Mediators nina, TppaPlugin plugin, TppaSource source, Jobs jobs, OtherUsers others, CameraBlock camera, Func<bool> isSequenceRunning,
    Func<bool> isMountSteered, Action<string> logWarning, TimeProvider time = null)
{
    private const string Area = "tppa";
    public const string AlignJob = Area + ".align";

    /// <summary>TPPA begins within the message. After this time nobody expects the mount to move any more.</summary>
    internal static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(15);

    /// <summary>For the mount to stop, the exposure to end and the camera to be read out.</summary>
    internal static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(60);

    /// <summary>Less than what a client waits for its answer.</summary>
    internal static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(8);

    /// <summary>A stop that comes before TPPA has really begun has no effect, so it is sent until it has one.</summary>
    internal static readonly TimeSpan RepeatStop = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

    /// <summary>The user turns the screws meanwhile.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromHours(6);

    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly DriverCalls calls = new(logWarning, time, "The plugin TPPA");
    private readonly ForeignRead<TppaRun> run = new(plugin.ReadRun, time ?? TimeProvider.System);
    private readonly ForeignRead<CommandResult> refusal = new(plugin.Refuse, time ?? TimeProvider.System);

    /// <summary>The last start message, as long as TPPA has not returned from it.</summary>
    private volatile Task starting = Task.CompletedTask;

    public async Task<CommandResult> StartAsync(TppaSettings settings)
    {
        if (await RefusePluginAsync().ConfigureAwait(false) is { } notUsable) return notUsable;
        if (!starting.IsCompleted || await TryReadAsync().ConfigureAwait(false) is not { } now) return NotResponding();
        // TPPA also ends the guiding
        return jobs.Start(new JobPlan(AlignJob, ["camera", "mount", "filterwheel", "guider"], job => AlignAsync(job, settings))
        {
            Timeout = Timeout,
            CancelGrace = StopLimit + ForeignRead<TppaRun>.Limit * 2
        }, () => Refuse(settings, now));
    }

    private CommandResult Refuse(TppaSettings settings, TppaRun now)
    {
        if (now.IsRunning) return Jobs.Busy(Area, "An alignment is running already");
        if (nina.Camera.GetInfo()?.Connected != true) return Devices.NotConnected("camera");
        TelescopeInfo mount = nina.Telescope.GetInfo();
        if (mount?.Connected == true)
        {
            if (mount.AtPark) return CommandResult.Failed(409, "mount.parked", "The mount is parked");
            if (mount.Slewing) return CommandResult.Failed(409, "mount.slewing", "The mount is slewing already");
        }
        else if (!settings.ManualMode) return Devices.NotConnected("mount");
        if (settings.Filter != null)
        {
            if (nina.FilterWheel.GetInfo()?.Connected != true) return Devices.NotConnected("filterwheel");
            if (nina.Profile.ActiveProfile.FilterWheelSettings.FilterWheelFilters.ToArray().All(filter => filter?.Name != settings.Filter))
            {
                return CommandResult.Failed(409, "filterwheel.noSuchFilter", $"The profile has no filter {settings.Filter}");
            }
        }
        if (isSequenceRunning()) return Jobs.Busy(Area, "A sequence is running");
        if (isMountSteered()) return Jobs.Busy(Area, "Somebody is moving the mount by hand");
        return others.Refuse(Area, RigDevices.Camera | RigDevices.Mount | RigDevices.FilterWheel) ?? camera.Check();
    }

    private Task<object> AlignAsync(JobContext job, TppaSettings settings) =>
        // So that the shutdown at the end of the night also finds one that has not begun yet
        StoppableWork.PolarAlignment.RunAsync(job.Token, async token =>
        {
            if (await TryReadAsync().ConfigureAwait(false) is not { } before) throw new JobFailedException($"{Area}.notResponding", "The plugin TPPA does not respond");
            // Started at the computer in the meantime
            if (before.IsRunning) throw new JobFailedException($"{Area}.busy", "An alignment is running already");
            token.ThrowIfCancellationRequested();
            Task sent = starting = plugin.SendStart(settings);
            try
            {
                TppaRun now = await WaitForStartAsync(sent, token).ConfigureAwait(false);
                // TPPA passes over what it does not know, and these two decide whether and where the mount moves
                if (now.ManualMode != settings.ManualMode || now.StartFromCurrentPosition != settings.StartFromCurrentPosition)
                {
                    bool ended = await StopUntilEndedAsync(() => false, StopLimit).ConfigureAwait(false);
                    throw new JobFailedException($"{Area}.failed", "TPPA did not take the settings and was told to stop") { NotStopped = !ended };
                }
                while ((now = await TryReadAsync().ConfigureAwait(false)) is not { IsRunning: false }) await Task.Delay(Interval, time, token).ConfigureAwait(false);
                // Otherwise the job could end before the topic has the last values
                await source.RefreshAsync().ConfigureAwait(false);
                return Result(now);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (await StopUntilEndedAsync(() => !sent.IsCompleted, StopLimit).ConfigureAwait(false)) throw;
                StopIfLate(sent);
                throw new JobFailedException($"{Area}.notStopped", "TPPA does not stop. The mount may still move") { NotStopped = true };
            }
        });

    private async Task<TppaRun> WaitForStartAsync(Task sent, CancellationToken token)
    {
        long begin = time.GetTimestamp();
        while (true)
        {
            // First: what TPPA says has to be from after the message
            bool delivered = sent.IsCompleted;
            TppaRun now = await TryReadAsync().ConfigureAwait(false);
            if (now is { IsRunning: true }) return now;
            if (sent.IsFaulted) throw new JobFailedException($"{Area}.failed", sent.Exception.InnerException!.Message);
            if (delivered && now is { Status: "FAILED", Issues.Count: > 0 }) throw Refused(now);
            if (time.GetElapsedTime(begin) >= StartLimit)
            {
                if (delivered) throw new JobFailedException($"{Area}.notStarted", "TPPA has not started. The log of NINA may say why");
                StopIfLate(sent);
                throw new JobFailedException($"{Area}.notResponding", "The plugin TPPA does not respond");
            }
            await Task.Delay(Interval, time, token).ConfigureAwait(false);
        }
    }

    /// <summary>The user has been told that nothing happens, so the mount must not move once TPPA gets to the message after all.</summary>
    private void StopIfLate(Task sent) => _ = Task.Run(async () =>
    {
        await Task.WhenAny(sent).ConfigureAwait(false);
        if (await TryReadAsync().ConfigureAwait(false) is { IsRunning: false }) return;
        bool ended = await StopUntilEndedAsync(() => false, StopLimit).ConfigureAwait(false);
        logWarning($"v3: TPPA started too late and was {(ended ? "stopped" : "told to stop, but goes on")}");
    });

    private object Result(TppaRun ended) => ended.Status switch
    {
        "FINISHED" or "SKIPPED" => source.Topic.Last,
        "FAILED" => throw (ended.Issues.Count > 0 ? Refused(ended) : new JobFailedException($"{Area}.failed", "TPPA gave up. The log of NINA says why")),
        // In its window
        _ => throw new OperationCanceledException()
    };

    private static JobFailedException Refused(TppaRun now) => new($"{Area}.refused", string.Join(" ", now.Issues));

    /// <summary>Whoever has started it. Sent first and in any case: what we know of TPPA may be wrong.</summary>
    public async Task<CommandResult> StopAsync()
    {
        SendStop();
        jobs.CancelTypes(AlignJob);
        if (await RefusePluginAsync().ConfigureAwait(false) is { } notUsable) return notUsable;
        bool ended = await StopUntilEndedAsync(() => jobs.IsAtWork(AlignJob) || !starting.IsCompleted, AnswerLimit).ConfigureAwait(false);
        await source.RefreshAsync().ConfigureAwait(false);
        if (!ended) return CommandResult.Failed(500, $"{Area}.notStopped", "TPPA was told to stop, but has not ended yet");
        return source.Topic.InActiveSequence
            ? CommandResult.Failed(409, $"{Area}.inSequence", "The alignment belongs to the sequence and ends with it")
            : Devices.Done;
    }

    /// <summary>
    /// The mount was told to stop: the next slew of TPPA must not follow. In the manual mode TPPA moves nothing, and the stop is
    /// the end of a movement the user steers towards the next picture.
    /// </summary>
    public void StopMoving() => _ = Task.Run(async () =>
    {
        TppaRun now = await TryReadAsync().ConfigureAwait(false);
        if (now is { IsRunning: true, ManualMode: true } || (now is { IsRunning: false } && !jobs.IsAtWork(AlignJob) && starting.IsCompleted)) return;
        await StopAsync().ConfigureAwait(false);
    });

    /// <returns>False if it is still running after this time.</returns>
    private async Task<bool> StopUntilEndedAsync(Func<bool> mayStillBegin, TimeSpan limit)
    {
        long begin = time.GetTimestamp();
        TimeSpan next = TimeSpan.Zero;
        while (true)
        {
            TimeSpan passed = time.GetElapsedTime(begin);
            if (passed >= next)
            {
                SendStop(isStuck: passed >= RepeatStop);
                next = passed + RepeatStop;
            }
            if (!mayStillBegin() && await TryReadAsync().ConfigureAwait(false) is { IsRunning: false }) return true;
            if (passed >= limit) return false;
            await Task.Delay(Interval, time).ConfigureAwait(false);
        }
    }

    /// <summary>Not waited for: one that hangs must not keep the next one from being sent.</summary>
    private void SendStop(bool isStuck = false) => plugin.SendStop(isStuck).ContinueWith(
        sent => logWarning($"v3: the stop could not be sent to TPPA: {sent.Exception!.InnerException}"), TaskContinuationOptions.OnlyOnFaulted);

    /// <summary>Before the next picture; the topic tells when it stands. Also reaches the instruction of a sequence.</summary>
    public Task<CommandResult> PauseAsync() => SendWhileRunningAsync(plugin.SendPause);

    public Task<CommandResult> ResumeAsync() => SendWhileRunningAsync(plugin.SendResume);

    private async Task<CommandResult> SendWhileRunningAsync(Func<Task> send)
    {
        if (await RefusePluginAsync().ConfigureAwait(false) is { } notUsable) return notUsable;
        if (await TryReadAsync().ConfigureAwait(false) is not { } now) return NotResponding();
        if (!now.IsRunning && !source.Topic.InActiveSequence) return CommandResult.Failed(409, $"{Area}.notRunning", "No alignment is running");
        return await calls.RunAsync(Area, async () =>
        {
            await send().ConfigureAwait(false);
            return Devices.Done;
        }).ConfigureAwait(false);
    }

    private async Task<CommandResult> RefusePluginAsync()
    {
        try
        {
            return await refusal.RunAsync().ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return NotResponding();
        }
    }

    /// <summary>Null if TPPA does not say. While one runs that is no reason to believe that it has ended.</summary>
    private async Task<TppaRun> TryReadAsync()
    {
        try
        {
            return await run.RunAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static CommandResult NotResponding() => CommandResult.Failed(500, $"{Area}.notResponding", "The plugin TPPA does not respond");
}
