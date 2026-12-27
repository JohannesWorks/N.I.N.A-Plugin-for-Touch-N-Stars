using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Serialization;
using NINA.Astrometry;
using NINA.Core.Enum;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Platform;

namespace TouchNStars.Server.V3.Domains;

internal sealed record MountProgress([property: JsonPropertyName("step")] string Step);

/// <param name="AtPark">False for a mount without a park position: NINA slews that to the pole and stops tracking.</param>
internal sealed record ParkResult([property: JsonPropertyName("atPark")] bool AtPark);

/// <summary>
/// Slews, park, home and what goes with them. One movement at a time: while a job of these or a press on <c>/ws/mount</c>
/// is at work, the next one is refused. There is one stop for all of them, that of <see cref="ManualSlew"/>, and whatever
/// ends a job early goes through it too, because NINA often only ends the waiting and leaves the mount moving.
/// </summary>
internal sealed class MountCommands
{
    private const string Topic = "mount";
    public const string SlewJob = Topic + ".slew";
    public const string ParkJob = Topic + ".park";
    public const string UnparkJob = Topic + ".unpark";
    public const string HomeJob = Topic + ".home";
    private static readonly string[] Movements = [SlewJob, ParkJob, UnparkJob, HomeJob];

    /// <summary>NINA itself gives up after 10.</summary>
    private static readonly TimeSpan MoveTimeout = TimeSpan.FromMinutes(12);

    /// <summary>Many attempts with long exposures, and minutes between them.</summary>
    private static readonly TimeSpan CenterTimeout = TimeSpan.FromHours(1);

    /// <summary>The stop is confirmed after 15 seconds at most, and may have to be sent twice.</summary>
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan LookInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>For a mount to say that it is parked or at home; NINA has waited for the next poll already.</summary>
    private static readonly TimeSpan ArrivesWithin = TimeSpan.FromSeconds(10);

    /// <summary>For a driver to tell its new tracking mode. Less than <see cref="DriverCalls.Limit"/>.</summary>
    private static readonly TimeSpan TracksWithin = TimeSpan.FromSeconds(6);

    /// <summary>After an abort. INDI reports a movement for 3 seconds after its end.</summary>
    private static readonly TimeSpan BrakesWithin = TimeSpan.FromSeconds(4);

    /// <summary>For asking the driver whether the mount moves.</summary>
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(2);

    /// <summary>A sync also waits for the mount to settle, as long as the profile says.</summary>
    private static readonly TimeSpan SyncLimit = TimeSpan.FromSeconds(20);

    /// <summary>Degrees. Far more than any mount misses a target by, far less than what is left of most slews that were stopped.</summary>
    private const double MaximumDistance = 1;

    /// <summary>Where NINA and its drivers write why a mount did not do it.</summary>
    private static readonly string[] LogFiles = ["TelescopeVM.cs", "AscomTelescope.cs", "IndiTelescope.cs", "INDITelescope.cs", "OnStepXTelescope.cs"];

    private readonly Mediators nina;
    private readonly Jobs jobs;
    private readonly DriverCalls calls;
    private readonly OtherUsers others;
    private readonly ISlewableMount mount;
    private readonly ManualSlew slew;
    private readonly CameraBlock camera;
    private readonly ConnectErrors errors;
    private readonly Func<bool> shutdownParks;
    private readonly SlewClient client = new(() => true, (_, _) => { });
    private readonly object stopping = new();
    private readonly object asking = new();
    private Task<bool> question = Task.FromResult(false);

    /// <summary>Of the job that began last.</summary>
    private volatile MountCalls lastCalls;

    /// <param name="shutdownParks">Whether the shutdown at the end of the night is parking: from then on the mount is its own.</param>
    public MountCommands(Mediators nina, Jobs jobs, DriverCalls calls, OtherUsers others, ISlewableMount mount, ManualSlew slew,
        CameraBlock camera, INinaLog log, Func<bool> shutdownParks, Action<string> logWarning)
    {
        this.shutdownParks = shutdownParks;
        this.nina = nina;
        this.jobs = jobs;
        this.calls = calls;
        this.others = others;
        this.mount = mount;
        this.slew = slew;
        this.camera = camera;
        errors = new ConnectErrors(log);
        slew.IsTaken = () => IsAtWork;
        slew.StopRequested += () =>
        {
            jobs.CancelTypes(Movements);
            // Those of before a restart of this server
            StoppableWork.MountMove.Stop();
            StoppableWork.Centering.Stop();
            V3Platform.StopMovingMount(logWarning);
        };
    }

    /// <summary>Whether a job moves the mount, also between two movements and also one of before a restart of this server.</summary>
    public bool IsAtWork => Movements.Any(jobs.IsAtWork) || IsOldOneAtWork;

    private bool IsOnlyOldOneAtWork => IsOldOneAtWork && !Movements.Any(jobs.IsAtWork);

    private static bool IsOldOneAtWork => StoppableWork.MountMove.IsRunning || StoppableWork.Centering.IsRunning;

    private TelescopeInfo Info => nina.Telescope.GetInfo();

    private bool IsConnected => Info?.Connected == true;

    private ITelescope Device => nina.Telescope.GetDevice() as ITelescope ?? throw Devices.ConnectionLost(Topic);

    // Movements

    /// <param name="target">J2000.</param>
    /// <param name="positionAngle">Degrees; also turns the rotator. Only together with <paramref name="center"/>.</param>
    public CommandResult Slew(Coordinates target, bool center, double? positionAngle)
    {
        string[] uses = !center ? [Topic] : positionAngle == null ? [Topic, "camera", "filterwheel"] : [Topic, "camera", "filterwheel", "rotator"];
        RigDevices devices = center ? RigDevices.Mount | RigDevices.Camera | RigDevices.FilterWheel : RigDevices.Mount | RigDevices.Camera;
        return jobs.Start(Movement(SlewJob, center ? StoppableWork.Centering : StoppableWork.MountMove, center ? CenterTimeout : MoveTimeout,
            (telescope, job, token) => center ? CenterAsync(telescope, target, positionAngle, job, token) : SlewAsync(telescope, target, job, token)) with { Uses = uses },
            () => CheckMovement(info => info.CanSlew, "slew", devices) ?? RoofObstacle() ?? (center ? CheckCentering(positionAngle != null) : null));
    }

    private CommandResult CheckCentering(bool rotates)
    {
        if (nina.Camera.GetInfo()?.Connected != true) return Devices.NotConnected("camera");
        if (rotates && nina.Rotator.GetInfo()?.Connected != true) return Devices.NotConnected("rotator");
        if (!(nina.Profile.ActiveProfile.TelescopeSettings.FocalLength > 0))
        {
            return CommandResult.Failed(409, "images.noFocalLength", "The profile has no focal length of the telescope");
        }
        return camera.Check();
    }

    private static async Task<object> SlewAsync(ITelescopeMediator telescope, Coordinates target, JobContext job, CancellationToken token)
    {
        job.Report(new MountProgress("slewing"));
        await telescope.SlewToCoordinatesAsync(target, token).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// Every slew of a job, those of a centering too. Fails unless the mount is there: some drivers keep an error to themselves,
    /// and NINA also says yes to a slew that was stopped in NINA, after which a centering would send the mount off again.
    /// </summary>
    private async Task<bool> CheckedSlewAsync(Coordinates target, Func<Task<bool>> slewing)
    {
        using ConnectErrors.Watch watch = errors.Listen(LogFiles);
        try
        {
            if (!await slewing().ConfigureAwait(false)) throw Failed("slewFailed", watch, "The mount did not slew to the target");
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or JobFailedException) && IsConnected)
        {
            // The drivers of PINS throw what the others log
            throw Failed("slewFailed", watch, ex.Message);
        }
        double distance = Distance(nina.Telescope.GetCurrentPosition().Transform(Epoch.J2000), target.Transform(Epoch.J2000));
        if (distance > MaximumDistance) throw new JobFailedException($"{Topic}.notReached", watch.OwnReason ?? $"The mount stopped {distance:0.#} degrees away from the target");
        return true;
    }

    /// <summary>Every command of a job on its way to the mount.</summary>
    /// <param name="device">The mount the job began with. Another one, or the same after a new connection, is not its business.</param>
    private Task<bool> SendAsync(object device, string command, object[] args, Func<Task<bool>> call)
    {
        if (!ReferenceEquals(nina.Telescope.GetDevice(), device)) throw Devices.ConnectionLost(Topic);
        ThrowIfRoofCloses(command);
        return command == nameof(ITelescopeMediator.SlewToCoordinatesAsync) && args[0] is Coordinates target ? CheckedSlewAsync(target, call) : call();
    }

    /// <summary>In degrees on the sky.</summary>
    private static double Distance(Coordinates a, Coordinates b)
    {
        double decA = AstroUtil.ToRadians(a.Dec), decB = AstroUtil.ToRadians(b.Dec);
        double sine = Math.Pow(Math.Sin((decA - decB) / 2), 2)
            + Math.Cos(decA) * Math.Cos(decB) * Math.Pow(Math.Sin(AstroUtil.ToRadians(a.RADegrees - b.RADegrees) / 2), 2);
        return AstroUtil.ToDegree(2 * Math.Asin(Math.Min(1, Math.Sqrt(sine))));
    }

    private async Task<object> CenterAsync(ITelescopeMediator telescope, Coordinates target, double? positionAngle, JobContext job, CancellationToken token)
    {
        // As NINA's framing assistant: no sequence begins meanwhile, and nobody else takes pictures
        camera.Take();
        try
        {
            job.Report(new MountProgress("slewing"));
            using ConnectErrors.Watch watch = errors.Listen(LogFiles);
            await Centering.RunAsync(nina, telescope, target, positionAngle, step => job.Report(new MountProgress(step)), watch, token).ConfigureAwait(false);
            return null;
        }
        finally
        {
            camera.Release();
        }
    }

    /// <summary>A mount that is parked already stays as it is.</summary>
    public CommandResult Park() => jobs.Start(Movement(ParkJob, StoppableWork.MountMove, MoveTimeout, async (telescope, _, token) =>
    {
        if (Device.AtPark) return new ParkResult(true);
        bool canPark = Info.CanPark;
        // NINA ends every failure with this line, and also a success without a park position
        using ConnectErrors.Watch watch = errors.Listen(LogFiles, "Mount failed to park");
        using var statusLine = new Devices.StatusLine(nina);
        bool done = await telescope.ParkTelescope(statusLine, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // Some drivers keep an error to themselves. Without a park position NINA says no although it worked
        bool reached = await Becomes(() => canPark ? Device.AtPark : !Device.TrackingEnabled, token).ConfigureAwait(false);
        if (reached && (canPark ? done : watch.OwnReason == null)) return new ParkResult(canPark);
        throw Failed("notReached", watch, "The mount does not say that it is parked");
    }), () => IsConnected && Info.AtPark ? null : CheckMovement(info => info.CanPark || info.CanSlew, "park", RigDevices.Mount | RigDevices.Camera));

    public CommandResult Home() => jobs.Start(Movement(HomeJob, StoppableWork.MountMove, MoveTimeout, async (telescope, _, token) =>
    {
        // NINA would say for ever that it is on its way home
        if (Device.AtHome) return null;
        using ConnectErrors.Watch watch = errors.Listen(LogFiles);
        using var statusLine = new Devices.StatusLine(nina);
        bool done = await telescope.FindHome(statusLine, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (done && await Becomes(() => Device.AtHome, token).ConfigureAwait(false)) return null;
        throw Failed("notReached", watch, "The mount does not say that it is at its home position");
    }), () => CheckMovement(info => info.CanFindHome, "find its home position", RigDevices.Mount | RigDevices.Camera) ?? RoofObstacle());

    /// <summary>Only ever on this command, never as a part of another one. NINA switches tracking off afterwards.</summary>
    public CommandResult Unpark() => jobs.Start(Movement(UnparkJob, StoppableWork.MountMove, MoveTimeout, async (telescope, _, token) =>
    {
        if (!Device.AtPark) return null;
        using ConnectErrors.Watch watch = errors.Listen(LogFiles);
        using var statusLine = new Devices.StatusLine(nina);
        bool done = await telescope.UnparkTelescope(statusLine, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (done && await Becomes(() => !Device.AtPark, token).ConfigureAwait(false)) return null;
        throw Failed("notReached", watch, "The mount says that it is still parked");
    }), () =>
    {
        if (!IsConnected) return Devices.NotConnected(Topic);
        if (nina.Profile.ActiveProfile.DomeSettings.RefuseUnparkWithoutShutterOpen && nina.Dome.GetInfo() is not { Connected: true, ShutterStatus: ShutterState.ShutterOpen })
        {
            return CommandResult.Failed(409, $"{Topic}.shutterNotOpen", "The profile wants an open shutter before the mount is unparked");
        }
        if (RoofObstacle(isUnpark: true) is { } roof) return roof;
        if (IsOldOneAtWork) return OldOneAtWork;
        if (slew.Obstacle() is { Code: not "mount.parked" } obstacle) return CommandResult.Failed(409, obstacle.Code, obstacle.Message);
        return others.Refuse(Topic, RigDevices.Mount);
    });

    private CommandResult CheckMovement(Func<TelescopeInfo, bool> possible, string what, RigDevices devices)
    {
        if (!IsConnected) return Devices.NotConnected(Topic);
        if (!possible(Info)) return Devices.NotSupported(Topic, what);
        if (IsOldOneAtWork) return OldOneAtWork;
        if (slew.Obstacle() is { } obstacle) return CommandResult.Failed(409, obstacle.Code, obstacle.Message);
        // NINA would let a second slew wait for the first one, and a park go into it
        if (IsMovingAsync().GetAwaiter().GetResult() ?? Info.Slewing) return Slewing;
        return others.Refuse(Topic, devices);
    }

    private static CommandResult Slewing => CommandResult.Failed(409, $"{Topic}.slewing", "The mount is slewing already");

    private static CommandResult OldOneAtWork => Jobs.Busy(Topic, "A movement that began before the plugin restarted is still at work");

    /// <summary>
    /// A mount that leaves its park or home position could get into the way of a roof that closes. Parking stays allowed.
    /// NINA only asks the dome now and then, so our own closing counts from its beginning.
    /// </summary>
    private CommandResult RoofObstacle(bool isUnpark = false)
    {
        bool closes = jobs.IsAtWork(DomeCommands.CloseJob) || nina.Dome.GetInfo() is { Connected: true, ShutterStatus: ShutterState.ShutterClosing };
        if (!closes) return null;
        return isUnpark ? CommandResult.Failed(409, $"{Topic}.shutterNotOpen", "The roof is closing") : Jobs.Busy(Topic, "The roof is closing");
    }

    /// <summary>Before every single command, as the roof may have begun to close since the job began.</summary>
    private void ThrowIfRoofCloses(string command)
    {
        if (command is nameof(ITelescopeMediator.ParkTelescope) or nameof(ITelescopeMediator.Sync)) return;
        if (RoofObstacle(command == nameof(ITelescopeMediator.UnparkTelescope))?.Body is ErrorInfo error) throw new JobFailedException(error.Code, error.Message);
    }

    /// <summary>
    /// Null if the driver does not answer. One question at a time, as each one to a driver that hangs would keep a thread; and
    /// always one of its own, as an older one may have been answered before the mount began to move.
    /// </summary>
    private async Task<bool?> IsMovingAsync()
    {
        long began = Environment.TickCount64;
        while (true)
        {
            Task<bool> current;
            bool isOwn;
            lock (asking)
            {
                isOwn = question.IsCompleted;
                current = isOwn ? question = Task.Run(mount.IsMoving) : question;
            }
            TimeSpan left = ReadLimit - TimeSpan.FromMilliseconds(Environment.TickCount64 - began);
            if (await Task.WhenAny(current, Task.Delay(left > TimeSpan.Zero ? left : TimeSpan.Zero)).ConfigureAwait(false) != current) return null;
            if (isOwn) return current.IsCompletedSuccessfully ? current.Result : null;
        }
    }

    private static async Task<bool> Becomes(Func<bool> condition, CancellationToken token, TimeSpan? within = null)
    {
        for (long began = Environment.TickCount64; !condition();)
        {
            if (Environment.TickCount64 - began > (within ?? ArrivesWithin).TotalMilliseconds) return false;
            await Task.Delay(LookInterval, token).ConfigureAwait(false);
        }
        return true;
    }

    private static JobFailedException Failed(string code, ConnectErrors.Watch watch, string otherwise) => new($"{Topic}.{code}", watch.OwnReason ?? otherwise);

    // Ending a movement early

    private JobPlan Movement(string type, StoppableWork work, TimeSpan timeout, Func<ITelescopeMediator, JobContext, CancellationToken, Task<object>> move) =>
        new(type, [Topic], job => work.RunAsync(job.Token, token =>
        {
            object device = nina.Telescope.GetDevice();
            ITelescopeMediator telescope = MountCalls.Of(nina.Telescope, (command, args, call) => SendAsync(device, command, args, call), token);
            lastCalls = (MountCalls)(object)telescope;
            return StopIfCanceled(lastCalls, parks: type is ParkJob or HomeJob, token,
                () => Devices.WhileConnected(Topic, () => IsConnected, () => move(telescope, job, token)));
        }))
        {
            Timeout = timeout,
            CancelGrace = StopLimit,
            NotEnded = () => !IsConnected ? LostWhileStopping
                // It stands, only NINA is not done yet, for example with the filter
                : IsMovingAsync().GetAwaiter().GetResult() == false ? null
                : new ErrorInfo($"{Topic}.stopNotConfirmed", "It is not certain that the mount stands")
        };

    private static ErrorInfo LostWhileStopping => new($"{Topic}.notConnected", "The connection to the mount was lost while it was to stop");

    /// <summary>The job ends only when the mount stands, whoever ended it: a client, a stop, the shutdown or the time.</summary>
    private async Task<object> StopIfCanceled(MountCalls calls, bool parks, CancellationToken token, Func<Task<object>> move)
    {
        Task<ErrorInfo> before = slew.Stopped;
        // Not waited for: the driver may block until the mount is there, and NINA may take minutes to return
        Task<object> work = Task.Run(move, token);
        var canceled = new TaskCompletionSource();
        await using CancellationTokenRegistration canceling = token.Register(canceled.SetResult);
        await Task.WhenAny(work, canceled.Task).ConfigureAwait(false);
        if (!token.IsCancellationRequested) return await work.ConfigureAwait(false);

        ErrorInfo error = await ComeToRest(before, calls, parks).ConfigureAwait(false);
        await Task.WhenAny(work).ConfigureAwait(false);
        throw error == null ? new OperationCanceledException(token) : new JobFailedException(error.Code, error.Message) { NotStopped = true };
    }

    /// <summary>Unless the stop button has sent it already.</summary>
    /// <param name="before"><see cref="ManualSlew.Stopped"/> when the movement began.</param>
    private ErrorInfo SendStop(Task<ErrorInfo> before)
    {
        lock (stopping) return slew.Stopped == before ? slew.Stop(client, null) : null;
    }

    /// <summary>
    /// Stops the mount and goes on watching it until NINA has returned from the command as well: the driver may begin the
    /// movement only after the abort. Returns why it is not certain that the mount stands, or null.
    /// </summary>
    /// <param name="parks">Whether the movement is a park or a way home. Another one is not ours, such as that before the roof closes.</param>
    private async Task<ErrorInfo> ComeToRest(Task<ErrorInfo> before, MountCalls calls, bool parks)
    {
        ErrorInfo error = SendStop(before);
        bool stood = false, repeated = false;
        for (long sent = Environment.TickCount64; ; await Task.Delay(LookInterval).ConfigureAwait(false))
        {
            // In this order: what begins afterwards is seen the next time
            bool mayBegin = calls.IsUnderWay;
            bool? moves = await IsMovingAsync().ConfigureAwait(false);
            if (!IsConnected) return LostWhileStopping;
            if (shutdownParks()) return null;
            SlewableMountStatus now = mount.Status;
            bool isNewTarget = now.Target != null && now.Target != slew.StoppedTarget;
            bool isOfOthers = (now.ParksOrHomes && !parks) || (isNewTarget && !mayBegin);
            if (!mayBegin && (moves == false || now.AtPark || isOfOthers)) return null;

            if (moves == false)
            {
                stood = true;
                continue;
            }
            bool hasBegun = mayBegin && (isNewTarget || (stood && moves == true));
            bool brakesTooLong = !repeated && Environment.TickCount64 - sent > BrakesWithin.TotalMilliseconds;
            if (!isOfOthers && (hasBegun || brakesTooLong))
            {
                repeated |= brakesTooLong;
                stood = false;
                error = slew.Stop(client, null);
                sent = Environment.TickCount64;
            }
            else if (repeated && !mayBegin && (error != null || slew.Stopped.IsCompleted))
            {
                return error ?? await slew.Stopped.ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The same as <c>stop</c> on <c>/ws/mount</c>: ends every movement, whoever started it. The abort goes out at once; the
    /// answer comes when the mount stands and the next movement may begin.
    /// </summary>
    public async Task<CommandResult> StopAsync()
    {
        // Not those that begin after it
        Task ended = jobs.Returned(Movements);
        bool othersMove = V3Platform.MovesMount;
        if ((slew.Stop(client, null) ?? await slew.Stopped.ConfigureAwait(false)) is { } error)
        {
            return CommandResult.Failed(error.Code == $"{Topic}.notConnected" ? 409 : 500, error.Code, error.Message);
        }
        for (long began = Environment.TickCount64; !ended.IsCompleted || IsOnlyOldOneAtWork || (othersMove &= V3Platform.MovesMount); await Task.Delay(LookInterval).ConfigureAwait(false))
        {
            if (Environment.TickCount64 - began <= StopLimit.TotalMilliseconds) continue;
            if (IsOnlyOldOneAtWork || othersMove || lastCalls is { IsUnderWay: true })
            {
                return CommandResult.Failed(500, $"{Topic}.stopNotConfirmed", "The mount stands, but the driver has not returned from the movement and may begin it again");
            }
            // Only the filter or the guider keeps the job
            break;
        }
        // A movement that began only after the abort was stopped once more
        return await slew.Stopped.ConfigureAwait(false) is { } late ? CommandResult.Failed(500, late.Code, late.Message) : Devices.Done;
    }

    // Settings

    public Task<CommandResult> SetTrackingAsync(TrackingMode mode) => Change("tracking", DriverCalls.Limit, needsStanding: false, async () =>
    {
        if (Info.TrackingModes is { Count: > 0 } modes && mode != TrackingMode.Stopped && !modes.Contains(mode)) return Devices.NotSupported(Topic, $"track with the mode {mode}");
        using ConnectErrors.Watch watch = errors.Listen(LogFiles);
        // NINA asks the driver right afterwards and may still get the mode of before, as it keeps what a driver has said for a while
        return nina.Telescope.SetTrackingMode(mode) || await Becomes(() => Device.TrackingMode == mode, default, TracksWithin).ConfigureAwait(false)
            ? Devices.Done
            : CommandResult.Failed(500, $"{Topic}.failed", watch.OwnReason ?? "The mount did not take the tracking mode");
    });

    /// <summary>Where the mount points now becomes its park position.</summary>
    public Task<CommandResult> SetParkPositionAsync() => Change("setParkPosition", DriverCalls.Limit, needsStanding: true, () =>
    {
        if (!Info.CanSetPark) return Task.FromResult(Devices.NotSupported(Topic, "store a park position"));
        using ConnectErrors.Watch watch = errors.Listen(LogFiles);
        Device.Setpark();
        // Some drivers of NINA only log an error
        return Task.FromResult(watch.OwnReason is { } reason ? CommandResult.Failed(500, $"{Topic}.failed", reason) : Devices.Done);
    });

    /// <summary>Tells the mount where it points.</summary>
    /// <param name="position">J2000.</param>
    public Task<CommandResult> SyncAsync(Coordinates position) =>
        Change("sync", SyncLimit + TimeSpan.FromSeconds(nina.Profile.ActiveProfile.TelescopeSettings.SettleTime), needsStanding: true, async () =>
        {
            if (nina.Profile.ActiveProfile.TelescopeSettings.NoSync) return CommandResult.Failed(409, $"{Topic}.syncDisabled", "The profile forbids to synchronize the mount");
            using ConnectErrors.Watch watch = errors.Listen(LogFiles);
            return await nina.Telescope.Sync(position).ConfigureAwait(false)
                ? Devices.Done
                : CommandResult.Failed(500, $"{Topic}.failed", watch.OwnReason ?? "The mount did not take the position");
        });

    /// <summary>Not during a movement, and not of a parked mount.</summary>
    /// <param name="needsStanding">Also asks the driver, which alone knows of a slew by the hand controller.</param>
    private Task<CommandResult> Change(string name, TimeSpan limit, bool needsStanding, Func<Task<CommandResult>> change) =>
        calls.RunAsync(Topic, () => jobs.HoldAsync($"{Topic}.{name}", Topic, async () =>
        {
            if (!IsConnected) return Devices.NotConnected(Topic);
            if (slew.Obstacle() is { } obstacle) return CommandResult.Failed(409, obstacle.Code, obstacle.Message);
            if (IsOldOneAtWork) return OldOneAtWork;
            if (needsStanding && await IsMovingAsync().ConfigureAwait(false) == true) return Slewing;
            return others.Refuse(Topic, RigDevices.Mount) ?? await change().ConfigureAwait(false);
        }), limit: limit);
}
