using System;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NINA.Astrometry;
using NINA.Equipment.Equipment.MyDome;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces;
using NINA.Profile.Interfaces;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

internal sealed record AzimuthResult([property: JsonPropertyName("azimuth")] double Azimuth);

/// <summary>
/// Shutter and dome move on their own, so both can be under way at once. Not kept from anything by a running sequence:
/// a roof has to close at any time. What must not happen at the same time is in <see cref="DomeInterlock"/>.
/// </summary>
internal sealed class DomeCommands(Mediators nina, Jobs jobs, DriverCalls drivers)
{
    private const string Topic = "dome";
    private const string Shutter = "dome.shutter";

    /// <summary>Parking may close the shutter, and NINA ends an opening when it begins to park or to look for the home position.</summary>
    private const string OpenOrPark = "dome.openOrPark";
    private const string OpenJob = Topic + ".open";
    private const string CloseJob = Topic + ".close";
    private const string SlewJob = Topic + ".slew";
    private const string ParkJob = Topic + ".park";
    private const string HomeJob = Topic + ".home";
    private const string SyncJob = Topic + ".sync";
    private const string FollowJob = Topic + ".follow";

    /// <summary>A roof may take minutes, and closing may park the mount and the dome before.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(20);

    /// <summary>For reading a property; a driver that hangs must not keep anybody from closing the roof.</summary>
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan LookInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>NINA's own buttons for what ends a closing at its beginning, see <see cref="DomeInterlock"/>.</summary>
    private static readonly string[] NinaButtons = ["FindHomeCommand", "ParkCommand"];

    /// <summary>Some times the interval at which NINA asks the dome.</summary>
    private const int LooksForNews = 40;

    /// <summary>One minute. A dome that does not listen to the stop may well take longer to close, and NINA follows it then.</summary>
    private const int LooksForStop = 240;

    /// <summary>The last stop command, until a shutter command has waited for its effect.</summary>
    private Task lastStop;

    private DomeInfo Info => nina.Dome.GetInfo();

    private bool IsConnected => Info?.Connected == true;

    private IDome Device => nina.Dome.GetDevice() as IDome ?? throw Devices.ConnectionLost(Topic);

    /// <summary>From the dome itself, as NINA only asks it now and then. If it does not answer, what NINA knows.</summary>
    private ShutterState ReadShutter()
    {
        try
        {
            Task<ShutterState> reading = Task.Run(() => Device.ShutterStatus);
            if (reading.Wait(ReadLimit)) return reading.Result;
        }
        catch (AggregateException)
        {
        }
        return Info.ShutterStatus;
    }

    // The rules

    private DomeSituation Situation => new(
        Info.CanSetShutter, ReadShutter(), jobs.IsAtWork(OpenJob), jobs.IsAtWork(CloseJob), jobs.IsAtWork(ParkJob));

    private string RefusalOf(DomeIntent intent) => DomeInterlock.Refuses(intent, Situation);

    private CommandResult Refuse(DomeIntent intent) =>
        RefusalOf(intent) is { } code ? CommandResult.Failed(409, $"{Topic}.{code}", TextOf(code)) : null;

    private static string TextOf(string code) =>
        code == DomeInterlock.ShutterNotOpen ? "The shutter is not open" : "The shutter is closing, or will be at the end of parking";

    private JobPlan Plan(string type, string[] uses, string[] replaces, Func<JobContext, Task<object>> work) =>
        new(type, uses, job => Devices.WhileConnected(Topic, () => IsConnected, () => work(job)))
        {
            Timeout = Timeout,
            Replaces = replaces,
            // Whoever closes the roof right after a stop must not be told that it is closing already
            WaitsForEnding = [type],
            RefuseCancel = () => Refuse(DomeIntent.Cancel)
        };

    // Shutter

    /// <summary>
    /// Waits for the end of a home, whose beginning may still stop the shutter. Never for a closing: closing once more would then be
    /// answered with "is running", and the roof would open after it.
    /// </summary>
    public CommandResult Open() => jobs.Start(
        ShutterPlan(OpenJob, [Shutter, OpenOrPark], [], nina.Dome.OpenShutter) with { WaitsFor = [HomeJob] },
        () => CheckShutter() ?? Refuse(DomeIntent.Open));

    /// <summary>
    /// Ends an opening and a home that are under way. Waits for the end of the home and of a parking: both may still send the
    /// dome an <c>AbortSlew</c>, and the closing would not be sent again. So the end of the home would also stop a closing that
    /// NINA has begun meanwhile; then it is left to end by itself.
    /// </summary>
    public CommandResult Close() => jobs.Start(
        ShutterPlan(CloseJob, [Shutter], IsConnected && ReadShutter() == ShutterState.ShutterClosing ? [OpenJob] : [OpenJob, HomeJob], nina.Dome.CloseShutter) with { WaitsFor = [HomeJob, ParkJob] },
        () => CheckShutter() ?? Refuse(DomeIntent.Close));

    private CommandResult CheckShutter()
    {
        if (!IsConnected) return Devices.NotConnected(Topic);
        return Info.CanSetShutter ? null : Devices.NotSupported(Topic, "move its shutter");
    }

    private JobPlan ShutterPlan(string type, string[] uses, string[] replaces, Func<CancellationToken, Task<bool>> move) => Plan(type, uses, replaces, async job =>
    {
        bool opening = type == OpenJob;
        while (!opening && NinaButtons.Any(button => NinaViewModel.IsRunning(nina.Dome, button)))
        {
            await Task.Delay(LookInterval, job.Token).ConfigureAwait(false);
        }
        await WaitForStop(job.Token).ConfigureAwait(false);
        await WaitForNews(job.Token).ConfigureAwait(false);
        // By the parking it has waited for
        if (!opening && ReadShutter() == ShutterState.ShutterClosed) return null;
        // Reading takes a while, and a command to a dome that was stopped meanwhile is still carried out
        job.Token.ThrowIfCancellationRequested();
        bool done = await move(job.Token).ConfigureAwait(false);
        if (!done)
        {
            job.Token.ThrowIfCancellationRequested();
            throw Refusal(opening);
        }
        // NINA says yes as soon as nothing moves any more, wherever the shutter has stopped
        ShutterState now;
        while ((now = ReadShutter()) == (opening ? ShutterState.ShutterOpening : ShutterState.ShutterClosing))
        {
            await Task.Delay(LookInterval, job.Token).ConfigureAwait(false);
        }
        if (now == (opening ? ShutterState.ShutterOpen : ShutterState.ShutterClosed)) return null;
        job.Token.ThrowIfCancellationRequested();
        throw NotReached(now);
    });

    /// <summary>
    /// As long as a stopped shutter still says that it closes, NINA would not send another closing but wait for the end of that one, and
    /// the roof would stay half open.
    /// </summary>
    private async Task WaitForStop(CancellationToken token)
    {
        if (Volatile.Read(ref lastStop) is not { } stop) return;
        await stop.WaitAsync(token).ConfigureAwait(false);
        for (int i = 0; i < LooksForStop && ReadShutter() is (ShutterState.ShutterOpening or ShutterState.ShutterClosing); i++)
        {
            await Task.Delay(LookInterval, token).ConfigureAwait(false);
        }
        Interlocked.CompareExchange(ref lastStop, null, stop);
    }

    /// <summary>
    /// NINA does nothing if it believes that the shutter is there already. Right after another command that is what it was
    /// before, so it first has to notice.
    /// </summary>
    private async Task WaitForNews(CancellationToken token)
    {
        for (int i = 0; i < LooksForNews && Info.ShutterStatus != ReadShutter(); i++)
        {
            await Task.Delay(LookInterval, token).ConfigureAwait(false);
        }
    }

    private static JobFailedException NotReached(ShutterState shutter) => new($"{Topic}.notReached", $"The shutter stopped at {shutter}");

    /// <summary>NINA refuses with a message on its screen only. The same questions again, to be able to say which one it was.</summary>
    private JobFailedException Refusal(bool opening)
    {
        if (!IsConnected) return Devices.ConnectionLost(Topic);
        IDomeSettings settings = nina.Profile.ActiveProfile.DomeSettings;
        TelescopeInfo mount = nina.Telescope.GetInfo();
        bool needsMount = settings.RefuseUnsafeShutterMove || (!opening && settings.ParkMountBeforeShutterMove);
        if (opening && nina.SafetyMonitor.GetInfo() is { Connected: true, IsSafe: false })
        {
            return Refused("unsafe", "The safety monitor reports unsafe conditions");
        }
        if (opening && settings.RefuseUnsafeShutterOpenSansSafetyDevice && nina.SafetyMonitor.GetInfo()?.Connected != true)
        {
            return Refused("safetyMonitorNotConnected", "The profile wants a safety monitor for opening, and none is connected");
        }
        if (needsMount && mount?.Connected != true) return Refused("mountNotConnected", "The profile wants a parked mount, and none is connected");
        if (settings.RefuseUnsafeShutterMove && !mount.AtPark) return Refused("mountNotParked", "The profile wants a parked mount");
        return NotReached(ReadShutter());

        static JobFailedException Refused(string code, string message) => new($"{Topic}.{code}", message);
    }

    // Motions

    /// <param name="azimuth">Degrees.</param>
    public CommandResult Slew(double azimuth) => jobs.Start(Motion(SlewJob, async token =>
    {
        // It would turn the dome back
        if (nina.DomeFollower.IsFollowing) await nina.Dome.DisableFollowing(token).ConfigureAwait(false);
        return await nina.Dome.SlewToAzimuth(azimuth, token).ConfigureAwait(false);
    }, () => new AzimuthResult(azimuth)), () => CheckMotion(info => info.CanSetAzimuth, "be slewed"));

    public CommandResult Park() => jobs.Start(Motion(ParkJob, nina.Dome.Park), () => CheckMotion(info => info.CanPark, "park"));

    public CommandResult Home() => jobs.Start(Motion(HomeJob, FindHome), () => CheckMotion(info => info.CanFindHome, "find its home position"));

    private async Task<bool> FindHome(CancellationToken token)
    {
        try
        {
            if (!await nina.Dome.FindHome(token).ConfigureAwait(false)) return false;
            // On PINS the driver returns when the dome has only begun to turn, and nobody stops it then
            while (Device.Slewing) await Task.Delay(LookInterval, token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            // A closing that replaces this one has not begun yet
            if (Device.Slewing && DomeInterlock.Refuses(DomeIntent.Cancel, Situation with { CloseJob = false }) == null) await Device.StopAll().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Turns the dome to where the mount points. Not with NINA's own method, which cannot be canceled.</summary>
    public CommandResult Sync() => jobs.Start(Motion(SyncJob, async token =>
    {
        TopocentricCoordinates target = nina.DomeFollower.GetSynchronizedDomeCoordinates(nina.Telescope.GetInfo());
        if (target == null) return false;
        if (nina.DomeFollower.IsDomeWithinTolerance(Angle.ByDegree(Info.Azimuth), target)) return true;
        return await nina.Dome.SlewToAzimuth(target.Azimuth.Degree, token).ConfigureAwait(false);
    }), () => CheckMotion(info => info.CanSetAzimuth, "be slewed") ?? CheckMount());

    private CommandResult CheckMount() => nina.Telescope.GetInfo()?.Connected == true ? null : Devices.NotConnected("mount");

    private CommandResult CheckMotion(Func<DomeInfo, bool> possible, string what)
    {
        if (!IsConnected) return Devices.NotConnected(Topic);
        return possible(Info) ? Refuse(DomeIntent.Turn) : Devices.NotSupported(Topic, what);
    }

    /// <summary>A newer motion replaces the one before, except a parking that may close the shutter.</summary>
    private JobPlan Motion(string type, Func<CancellationToken, Task<bool>> move, Func<object> result = null)
    {
        bool hasShutter = Info?.CanSetShutter == true;
        string[] replaces = [SlewJob, HomeJob, SyncJob];
        return Plan(type, type is ParkJob or HomeJob && hasShutter ? [Topic, OpenOrPark] : [Topic], hasShutter ? replaces : [.. replaces, ParkJob], async job =>
        {
            // It may have waited for the one before, and ends following the mount
            if (RefusalOf(DomeIntent.Turn) is { } code) throw new JobFailedException($"{Topic}.{code}", TextOf(code));
            job.Token.ThrowIfCancellationRequested();
            if (await move(job.Token).ConfigureAwait(false)) return result?.Invoke();
            job.Token.ThrowIfCancellationRequested();
            throw IsConnected ? new JobFailedException($"{Topic}.notReached", "The dome did not carry it out") : Devices.ConnectionLost(Topic);
        });
    }

    /// <summary>NINA takes the value at once, but waits until the dome stands still.</summary>
    public CommandResult Follow(bool enabled) => jobs.Start(Plan(FollowJob, ["dome.following"], [FollowJob], async job =>
    {
        bool done = false;
        try
        {
            done = enabled
                ? await nina.Dome.EnableFollowing(job.Token).ConfigureAwait(false)
                : await nina.Dome.DisableFollowing(job.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (job.Token.IsCancellationRequested)
        {
        }
        if (job.Token.IsCancellationRequested)
        {
            if (enabled) await nina.Dome.DisableFollowing(CancellationToken.None).ConfigureAwait(false);
            throw new OperationCanceledException();
        }
        return done ? null : throw new JobFailedException($"{Topic}.notReached", "NINA did not change following the mount");
    }), () =>
    {
        if (!IsConnected) return Devices.NotConnected(Topic);
        return Refuse(enabled ? DomeIntent.FollowOn : DomeIntent.FollowOff) ?? (enabled ? CheckMount() : null);
    });

    /// <summary>
    /// Stops everything, whoever started it, the shutter and following the mount included. Not with NINA's own button: that
    /// waits for the end of following before it tells the dome, and could stop a roof that is told to close meanwhile.
    /// </summary>
    public async Task<CommandResult> StopAsync()
    {
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref lastStop, sent.Task);
        try
        {
            return await StopNowAsync().ConfigureAwait(false);
        }
        finally
        {
            sent.SetResult();
        }
    }

    private Task<CommandResult> StopNowAsync()
    {
        jobs.CancelTypes(OpenJob, CloseJob, FollowJob, SlewJob, ParkJob, HomeJob, SyncJob);
        return drivers.RunAsync(Topic, async () =>
        {
            if (!IsConnected || nina.Dome.GetDevice() is not IDome dome) return Devices.NotConnected(Topic);
            Task stopping = StopAllAsync(dome);
            Task following = nina.Dome.DisableFollowing(CancellationToken.None);
            await stopping.ConfigureAwait(false);
            // Off at once; NINA only waits until its next look at the dome
            if (following.IsFaulted) await following.ConfigureAwait(false);
            return Devices.Done;
        }, urgent: true);
    }

    /// <summary>Keeps an exception until the end, so that following is switched off in any case.</summary>
    private static async Task StopAllAsync(IDome dome) => await dome.StopAll().ConfigureAwait(false);
}
