using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TouchNStars.Server.V3.Core;

internal enum SlewDirection { North, South, East, West }

internal enum MountAxis { Primary, Secondary }

/// <summary>What is known of the mount without asking its driver.</summary>
/// <param name="Device">The connected device, null without one. Another object is another connection.</param>
/// <param name="Target">Where NINA is slewing it to; the same object as long as it is the same slew.</param>
/// <param name="ParksOrHomes">NINA is about to park it or to send it home, or does so.</param>
/// <param name="DeviceId">The same for every connection of the same mount.</param>
internal readonly record struct SlewableMountStatus(object Device, bool AtPark, object Target, bool ParksOrHomes, bool CanMovePrimary, bool CanMoveSecondary, string DeviceId = null);

/// <summary>What manual slewing needs from a mount. Everything but <see cref="Status"/> may block as long as the driver likes.</summary>
internal interface ISlewableMount
{
    /// <summary>Whether a movement names its rate. Otherwise the rate is chosen beforehand, as in the hand controller of the mount.</summary>
    bool TakesRate { get; }

    SlewableMountStatus Status { get; }

    /// <summary>Asks the driver whether the mount moves, for whatever reason.</summary>
    bool IsMoving();

    /// <param name="sign">1 for east and north, -1 for west and south.</param>
    /// <param name="rate">Degrees per second, null unless <see cref="TakesRate"/>.</param>
    void Move(MountAxis axis, int sign, double? rate);

    void Stop(MountAxis axis);

    /// <summary>Ends every movement, also a slew to a target.</summary>
    void AbortSlew();
}

/// <summary>Somebody who steers. Both functions are called under the lock of <see cref="ManualSlew"/> and must not block.</summary>
/// <param name="tell">Its press with this number has ended for another reason than its own message.</param>
internal sealed class SlewClient(Func<bool> isConnected, Action<long, ErrorInfo> tell)
{
    /// <summary>The highest press that has ended. A message about it that arrives later is ignored.</summary>
    internal long LastEnded = long.MinValue;

    internal bool IsConnected => isConnected();

    internal void Tell(long press, ErrorInfo error) => tell(press, error);
}

internal enum SlewPhase { Idle, Moving, Stopping }

/// <param name="Client">Who steers; null unless <see cref="SlewPhase.Moving"/>.</param>
internal sealed record SlewState(SlewPhase Phase, SlewClient Client = null, long? Press = null, SlewDirection? Direction = null);

/// <summary>
/// Manual slewing: the mount moves while a client holds a direction and stops with the end of the press, whatever ends
/// it. One press at a time; whoever pressed first steers, everybody may stop.
/// <para>
/// No call of the driver is waited for, each has a thread of its own. So a stop goes out at once, also while a move still
/// blocks; as that move may take effect after the stop, the stop is sent again when the move has returned. A move waits
/// until all calls before it have returned, so an old stop never ends a new movement.
/// </para>
/// <para>
/// A stop is only repeated while nothing hints at a movement that is not ours, and only a client's stop aborts.
/// </para>
/// </summary>
internal sealed class ManualSlew : IDisposable
{
    /// <summary>A press ends when its client has not said for this long that it is still held.</summary>
    public static readonly TimeSpan HoldTimeout = TimeSpan.FromSeconds(2);
    /// <summary>A press ends when the driver was still busy for this long: nobody expects the mount to start any more.</summary>
    internal static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(2);

    internal static readonly TimeSpan WatchInterval = TimeSpan.FromMilliseconds(100);
    /// <summary>Until a refused stop is sent again, between the questions whether the mount stands, and how long the axes
    /// wait for an abort that does not return.</summary>
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(500);
    /// <summary>Until a stop is sent again because the mount still moves or the driver has not returned from it.</summary>
    internal static readonly TimeSpan RepeatInterval = TimeSpan.FromSeconds(1);
    internal const int MaximumRepeats = 2;
    /// <summary>Then the clients are told that the mount may still move. INDI reports a movement for 3 s after its end.</summary>
    internal static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(15);
    /// <summary>At the same time, when the driver does not return from them.</summary>
    internal const int MaximumStopCalls = 4;
    /// <summary>A mount that was cut off while we moved it is stopped once if it is back within this time.</summary>
    internal static readonly TimeSpan ReconnectTimeout = TimeSpan.FromSeconds(60);
    /// <summary>For the mount to report a movement after it is back; positions have to arrive first.</summary>
    internal static readonly TimeSpan ReconnectedWatch = TimeSpan.FromSeconds(5);
    /// <summary>For the mount to stand after that stop, longer than INDI reports a movement that is over.</summary>
    internal static readonly TimeSpan ReconnectedStopTime = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(3);

    private sealed class Press(SlewClient client, long number, SlewDirection direction, double? rate, TimeSpan now)
    {
        public readonly SlewClient Client = client;
        public readonly long Number = number;
        public readonly SlewDirection Direction = direction;
        public readonly double? Rate = rate;
        public readonly TimeSpan StartedAt = now;
        public TimeSpan HeardAt = now;
        /// <summary>From here on the mount may move because of it.</summary>
        public bool Begun;

        public MountAxis Axis => Direction is SlewDirection.East or SlewDirection.West ? MountAxis.Primary : MountAxis.Secondary;
        public int Sign => Direction is SlewDirection.East or SlewDirection.North ? 1 : -1;
    }

    /// <summary>From the end of a movement until the mount stands or nothing more can be done about it.</summary>
    private sealed class Stopping(MountAxis firstAxis, TimeSpan now)
    {
        public readonly MountAxis FirstAxis = firstAxis;
        public readonly TimeSpan StartedAt = now;
        /// <summary>What the mount did when it was stopped; anything else has begun since and is not to be stopped.</summary>
        public object Target;
        public bool ParksOrHomes;
        /// <summary>The end of a press is sent once, whatever else the mount does.</summary>
        public bool IsDue;
        /// <summary>For the next stop, or the next question once it is <see cref="TakenAt"/>.</summary>
        public TimeSpan NextAt = now;
        /// <summary>When the driver took the stop. NINA hides its errors, so the mount is watched until it stands.</summary>
        public TimeSpan? TakenAt;
        public int Repeats;
        public TimeSpan SentAt;
        /// <summary>Stops of the axes the driver has not returned from.</summary>
        public int Unanswered;
    }

    /// <summary>A mount we moved was disconnected before it was seen standing.</summary>
    private sealed class CutOff(Connection connection, MountAxis axis, TimeSpan now)
    {
        public readonly Connection Connection = connection;
        public readonly MountAxis Axis = axis;
        public readonly TimeSpan At = now;
        public TimeSpan? ConnectedAt;
        public bool Moves;
        public TimeSpan? StoppedAt;
        public TimeSpan NextAt = now;
        /// <summary>The driver has only now returned from the move, so it may just have begun.</summary>
        public bool IsLate;
    }

    /// <summary>What belongs to one connection of a mount. A call that hangs there may never return.</summary>
    private sealed class Connection(object device, string deviceId)
    {
        public readonly object Device = device;
        private readonly string id = deviceId;
        /// <summary>We have moved it and not seen it standing since.</summary>
        public MountAxis? MovedAxis;
        /// <summary>Calls the driver has not returned from.</summary>
        public int Calls;
        /// <summary>Those of them that stop.</summary>
        public int Stops;

        public bool IsSameMount(Connection other) => Device == other.Device || (id != null && id == other.id);
    }

    private readonly object gate = new();
    private readonly ISlewableMount mount;
    private readonly Action<string> logWarning;
    private readonly TimeProvider time;
    private readonly Action<Action> startCall;
    private readonly bool watches;

    private Press current;
    private Stopping stopping;
    private CutOff cutOff;
    private Connection connection = new(null, null);
    private bool watching;
    private bool disposed;
    private string lastWarning;
    private SlewState reported = new(SlewPhase.Idle);
    private TaskCompletionSource<ErrorInfo> stopped = Finished();

    /// <param name="startCall">Runs a call of the driver without waiting for it; by default on a new thread, because the
    /// thread pool may be exhausted just when the mount has to stop.</param>
    /// <param name="watches">False when a test calls <see cref="Tick"/> itself.</param>
    public ManualSlew(ISlewableMount mount, Action<string> logWarning, TimeProvider time = null, Action<Action> startCall = null, bool watches = true)
    {
        this.mount = mount;
        this.logWarning = logWarning;
        this.time = time ?? TimeProvider.System;
        this.startCall = startCall ?? StartThread;
        this.watches = watches;
    }

    /// <summary>Raised under the lock with every change.</summary>
    public event Action<SlewState> Changed;

    /// <summary>Raised under the lock when the mount may still move although it was to stop.</summary>
    public event Action<ErrorInfo> StopFailed;

    /// <summary>Raised under the lock with every <see cref="Stop"/>, once its abort is on its way: whoever moves the mount has to give up.</summary>
    public event Action StopRequested;

    /// <summary>Whether a command moves the mount, also between two of its movements. A press is refused then. Asked under the lock.</summary>
    public Func<bool> IsTaken { get; set; } = () => false;

    public SlewState State
    {
        get
        {
            lock (gate) return reported;
        }
    }

    /// <summary>
    /// Ends when the mount stands after the last <see cref="Stop"/>, with null, or with why that is not certain. Another
    /// task means another stop.
    /// </summary>
    public Task<ErrorInfo> Stopped
    {
        get
        {
            lock (gate) return stopped.Task;
        }
    }

    /// <summary>Where NINA was slewing the mount to when the last <see cref="Stop"/> was sent, null if it was not.</summary>
    public object StoppedTarget { get; private set; }

    /// <summary>Why the mount must not be told to move now, or null. Not asked of the driver.</summary>
    public ErrorInfo Obstacle()
    {
        lock (gate)
        {
            if (Obstacle(ReadStatus()) is { } obstacle) return obstacle;
            return reported.Phase == SlewPhase.Idle ? null : new ErrorInfo("mount.busy", "The mount is being moved by hand, or has not come to rest yet");
        }
    }

    // Monotonic: the clock of a Raspberry Pi gets set while the mount moves
    private TimeSpan Now => time.GetElapsedTime(0);

    private bool IsActive => current != null || stopping != null || cutOff != null || connection.Calls > 0 || connection.MovedAxis != null;

    /// <summary>Starts a press, or replaces the one of the same client. Returns why it may not, or null.</summary>
    /// <param name="number">Higher for every new press of a client. EmbedIO can swap two messages that arrive together,
    /// and a press must not start after its own release.</param>
    public ErrorInfo Move(SlewClient client, long number, SlewDirection direction, double? rate)
    {
        lock (gate)
        {
            if (number <= client.LastEnded) return null;
            if (current?.Client == client && number <= current.Number) return null;

            SlewableMountStatus? status = ReadStatus();
            var press = new Press(client, number, direction, rate, Now);
            ErrorInfo refusal;
            if (current != null && current.Client != client)
            {
                refusal = new ErrorInfo("mount.busy", "Another client is moving the mount");
            }
            else
            {
                if (current != null) End(null);
                refusal = Refusal(press, status);
            }
            if (refusal == null) current = press;
            else client.LastEnded = number;
            Step();
            return refusal;
        }
    }

    /// <summary>The press is still held.</summary>
    public void Hold(SlewClient client, long number)
    {
        lock (gate)
        {
            if (current?.Client == client && current.Number == number) current.HeardAt = Now;
        }
    }

    /// <summary>Ends the client's own presses up to this number, whatever it holds without one.</summary>
    public void Release(SlewClient client, long? number)
    {
        lock (gate)
        {
            if (current?.Client == client && current.Number <= (number ?? long.MaxValue)) End(null);
            client.LastEnded = Math.Max(client.LastEnded, number ?? long.MinValue);
            Step();
        }
    }

    /// <summary>
    /// Stops what moves the mount now, whoever it was, also a slew to a target. Aborts even if nothing seems to move,
    /// because drivers report a movement late or not at all. Returns why it cannot, or null.
    /// </summary>
    /// <param name="number">Ends the client's presses up to this one.</param>
    public ErrorInfo Stop(SlewClient client, long? number)
    {
        lock (gate)
        {
            client.LastEnded = Math.Max(client.LastEnded, number ?? long.MinValue);
            SlewableMountStatus? status = ReadStatus();
            StoppedTarget = status?.Target;
            if (current != null) End(null);
            ErrorInfo error = null;
            if (status is { Device: null })
            {
                error = NotConnected;
            }
            else if (connection.Stops >= MaximumStopCalls)
            {
                error = new ErrorInfo("mount.stopFailed", "The stop could not be sent: the driver does not answer");
            }
            else
            {
                cutOff = null;
                stopping = new Stopping(connection.MovedAxis ?? MountAxis.Primary, Now)
                {
                    Target = status?.Target,
                    ParksOrHomes = status is { ParksOrHomes: true },
                    NextAt = Now + RetryInterval
                };
                if (stopped.Task.IsCompleted) stopped = new TaskCompletionSource<ErrorInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
                SendAbort(stopping);
            }
            StopRequested?.Invoke();
            Step();
            return error;
        }
    }

    /// <summary>The connection of the client has ended.</summary>
    public void Leave(SlewClient client) => Release(client, long.MaxValue);

    /// <summary>Stops the mount and waits until the driver has taken it, but not forever.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            if (current != null) End(null);
            Step();
            long start = TimeProvider.System.GetTimestamp();
            while (stopping is { TakenAt: null } && ReadStatus() is not { Device: null } && TimeProvider.System.GetElapsedTime(start) < DisposeTimeout)
            {
                Monitor.Wait(gate, WatchInterval);
            }
        }
    }

    /// <summary>Does what is due. Returns false when there is nothing left to watch.</summary>
    internal bool Tick()
    {
        lock (gate)
        {
            Step();
            return IsActive;
        }
    }

    private static ErrorInfo NotConnected => new("mount.notConnected", "The mount is not connected");
    private static ErrorInfo Slewing => new("mount.slewing", "The mount is slewing already");

    private ErrorInfo Refusal(Press press, SlewableMountStatus? status)
    {
        if (disposed) return new ErrorInfo("server.unexpected", "The plugin is shutting down");
        if (mount.TakesRate && press.Rate is not (> 0 and < double.PositiveInfinity)) return new ErrorInfo("request.invalid", "A move needs a rate above 0");
        if (!mount.TakesRate && press.Rate != null) return new ErrorInfo("request.invalid", "The rate of this mount is chosen beforehand");

        if (Obstacle(status) is { } obstacle) return obstacle;
        if (IsTaken()) return Slewing;
        bool canMove = press.Axis == MountAxis.Primary ? status.Value.CanMovePrimary : status.Value.CanMoveSecondary;
        return canMove ? null : new ErrorInfo("mount.cannotMove", $"The mount cannot move {press.Direction.ToString().ToLowerInvariant()} by hand");
    }

    /// <summary>Why the mount must not be moved by hand, or null.</summary>
    private static ErrorInfo Obstacle(SlewableMountStatus? status) => status switch
    {
        null => new ErrorInfo("server.unexpected", "The state of the mount cannot be read"),
        { Device: null } => NotConnected,
        { AtPark: true } => new ErrorInfo("mount.parked", "The mount is parked"),
        { Target: not null } or { ParksOrHomes: true } => Slewing,
        _ => null
    };

    /// <summary>Once per reason: a driver that fails is asked several times a second.</summary>
    private void Warn(string what, Exception ex)
    {
        string reason = $"{what}: {ex.Message}";
        if (Interlocked.Exchange(ref lastWarning, reason) != reason) logWarning($"v3: {what}: {ex}");
    }

    /// <summary>Null when it cannot be read. Forgets a connection that has ended, but for a mount that may still move.</summary>
    private SlewableMountStatus? ReadStatus()
    {
        SlewableMountStatus status;
        try
        {
            status = mount.Status;
        }
        catch (Exception ex)
        {
            Warn("reading the mount for manual slewing failed", ex);
            return null;
        }
        if (status.Device != connection.Device)
        {
            if (current != null) End(NotConnected);
            if (cutOff?.StoppedAt != null) GiveUp();
            else if (cutOff != null) cutOff.ConnectedAt = null;
            if (connection.MovedAxis is { } moved && !disposed) cutOff = new CutOff(connection, moved, Now);
            // The way past NINA may still work when NINA has lost the mount; once, as nobody knows what comes next
            if (status.Device == null && stopping is { TakenAt: null, FirstAxis: var axis }) startCall(() => StopAxes(axis));
            stopped.TrySetResult(NotConnected);
            stopping = null;
            connection = new Connection(status.Device, status.DeviceId);
        }
        return status;
    }

    /// <summary>Ends the current press; the next <see cref="Step"/> stops the mount if it was moved.</summary>
    private void End(ErrorInfo reason)
    {
        Press press = current;
        current = null;
        press.Client.LastEnded = Math.Max(press.Client.LastEnded, press.Number);
        if (press.Begun) stopping = new Stopping(press.Axis, Now) { IsDue = true };
        if (reason != null) press.Client.Tell(press.Number, reason);
    }

    /// <summary>Called after every change and every <see cref="WatchInterval"/>.</summary>
    private void Step()
    {
        if (IsActive)
        {
            SlewableMountStatus? status = ReadStatus();
            if (current != null) CheckPress(status);
            if (stopping != null) GoOnStopping(status);
            else if (current is not { Begun: true }) LookAfterMovement(status);
            if (current is { Begun: false } && stopping is null or { TakenAt: not null } && connection.Calls == 0) SendMove(current);
        }
        Report();
        if (watches && IsActive && !watching)
        {
            watching = true;
            StartThread(Watch);
        }
    }

    private void CheckPress(SlewableMountStatus? status)
    {
        if (Obstacle(status) is { } obstacle) End(obstacle);
        else if (!current.Client.IsConnected) End(null);
        else if (Now - current.HeardAt > HoldTimeout) End(new ErrorInfo("mount.holdTimeout", $"Nothing heard for {HoldTimeout.TotalSeconds} s"));
        else if (!current.Begun && Now - current.StartedAt > StartTimeout) End(new ErrorInfo("mount.moveFailed", "The move could not be sent: the driver is still busy"));
    }

    private void GoOnStopping(SlewableMountStatus? status)
    {
        if (status is { Target: null }) stopping.Target = null;
        if (status is { ParksOrHomes: false }) stopping.ParksOrHomes = false;
        bool movesForAnotherReason = status is { } s && ((s.Target != null && s.Target != stopping.Target) || (s.ParksOrHomes && !stopping.ParksOrHomes));

        if (status is { AtPark: true } || (movesForAnotherReason && !stopping.IsDue))
        {
            stopping = null;
            connection.MovedAxis = null;
        }
        else if (Now - stopping.StartedAt > StopTimeout)
        {
            GiveUp();
        }
        // PINS waits 5 s for the answer to a stop. One call stays free for the next stop of a client
        else if (stopping.Unanswered > 0 && stopping.Repeats < MaximumRepeats && Now - stopping.SentAt >= RepeatInterval && connection.Stops < MaximumStopCalls - 1)
        {
            stopping.Repeats++;
            SendStop(stopping);
        }
        else if (Now >= stopping.NextAt)
        {
            if (stopping.TakenAt == null) SendStop(stopping);
            else if (current == null && connection.Calls == 0) AskWhetherItStands(stopping);
        }
    }

    /// <summary>Nothing more can be done, the user has to look.</summary>
    private void GiveUp()
    {
        stopping = null;
        cutOff = null;
        logWarning("v3: the mount may still move although it was to stop");
        var error = new ErrorInfo("mount.stopNotConfirmed", "It is not certain that the mount stands");
        stopped.TrySetResult(error);
        StopFailed?.Invoke(error);
    }

    /// <summary>What is left of a movement that nothing has ended for certain.</summary>
    private void LookAfterMovement(SlewableMountStatus? status)
    {
        if (status is not { } now) return;
        if (now.AtPark || now.Target != null || now.ParksOrHomes) connection.MovedAxis = null;
        if (cutOff == null) return;

        if (cutOff.ConnectedAt == null)
        {
            if (Now - cutOff.At > ReconnectTimeout) cutOff = null;
            if (cutOff == null || now.Device == null) return;
            if (!cutOff.Connection.IsSameMount(connection))
            {
                GiveUp();
                return;
            }
            cutOff.ConnectedAt = Now;
        }

        if (now.AtPark || now.Target != null || now.ParksOrHomes)
        {
            // Nothing is sent into a movement of NINA, but then the user has to know
            if (cutOff.IsLate && cutOff.StoppedAt == null) GiveUp();
            else cutOff = null;
        }
        else if (Now - (cutOff.StoppedAt ?? cutOff.ConnectedAt) > (cutOff.StoppedAt == null ? ReconnectedWatch : ReconnectedStopTime))
        {
            // Without an answer it is not known whether it moves
            if (connection.Calls > 0 || cutOff.StoppedAt != null) GiveUp();
            else cutOff = null;
        }
        else if (connection.Calls == 0 && Now >= cutOff.NextAt)
        {
            if (cutOff.Moves && cutOff.StoppedAt == null) StopOnce(cutOff);
            else AskWhetherItMoves(cutOff);
        }
    }

    private void StopOnce(CutOff lost)
    {
        lost.StoppedAt = Now;
        lost.NextAt = Now + RetryInterval;
        StartCall(true, () => StopAxes(lost.Axis), () => { });
    }

    private void AskWhetherItMoves(CutOff lost)
    {
        bool? moves = null;
        StartCall(false, () => Try(() => moves = mount.IsMoving()), () =>
        {
            if (cutOff != lost) return;
            if (lost.StoppedAt == null)
            {
                lost.Moves = moves == true;
                lost.NextAt = lost.Moves ? Now : Now + RetryInterval;
            }
            else if (moves == false) cutOff = null;
            else lost.NextAt = Now + RetryInterval;
        });
    }

    private void SendMove(Press press)
    {
        // Right after a movement of ours the mount may still be braking; otherwise somebody else moves it
        bool fromRest = stopping == null;
        ErrorInfo error = null;
        StartCall(false, () =>
        {
            try
            {
                if (fromRest && mount.IsMoving()) error = Slewing;
                else if (Begin(press)) mount.Move(press.Axis, press.Sign, press.Rate);
            }
            catch (Exception ex)
            {
                Warn($"moving the mount {press.Direction} failed", ex);
                error = new ErrorInfo("mount.moveFailed", ex.Message);
            }
        }, () =>
        {
            if (current != press)
            {
                // The move may have taken effect after the stop
                if (!press.Begun) return;
                connection.MovedAxis = press.Axis;
                stopping = new Stopping(press.Axis, Now) { IsDue = true };
            }
            else if (error != null)
            {
                End(error);
            }
        }, old =>
        {
            // A press that has begun since stops both axes with its end
            if (press.Begun && !disposed && old.IsSameMount(connection) && current is not { Begun: true }) cutOff = new CutOff(old, press.Axis, Now) { IsLate = true };
        });
    }

    /// <summary>False when the press has ended before the mount was asked to move.</summary>
    private bool Begin(Press press)
    {
        lock (gate)
        {
            if (current != press) return false;
            press.Begun = true;
            connection.MovedAxis = press.Axis;
            stopping = null;
            cutOff = null;
            lastWarning = null;
            return true;
        }
    }

    /// <summary>Before the axes, and never again: what moves later is something else.</summary>
    private void SendAbort(Stopping stop) => StartCall(true, () => Try(mount.AbortSlew), () =>
    {
        // Unless the axes did not wait any longer
        if (stop.TakenAt == null && stop.NextAt < TimeSpan.MaxValue) stop.NextAt = Now;
    });

    private void SendStop(Stopping stop)
    {
        if (connection.Stops >= MaximumStopCalls) return;
        stop.IsDue = false;
        stop.NextAt = TimeSpan.MaxValue;
        stop.SentAt = Now;
        stop.Unanswered++;
        bool taken = false;
        StartCall(true, () => taken = StopAxes(stop.FirstAxis), () =>
        {
            stop.Unanswered--;
            if (taken) stop.TakenAt = Now;
            stop.NextAt = Now + RetryInterval;
        });
    }

    private void AskWhetherItStands(Stopping stop)
    {
        bool moves = true;
        StartCall(false, () => Try(() => moves = mount.IsMoving()), () =>
        {
            stop.NextAt = Now + RetryInterval;
            if (!moves)
            {
                if (stopping != stop) return;
                stopping = null;
                connection.MovedAxis = null;
            }
            else if (stop.Repeats < MaximumRepeats && Now - stop.TakenAt >= RepeatInterval)
            {
                stop.Repeats++;
                stop.TakenAt = null;
                stop.NextAt = Now;
            }
        });
    }

    /// <summary>Returns whether the driver has taken it for both.</summary>
    private bool StopAxes(MountAxis first)
    {
        bool firstTaken = Try(() => mount.Stop(first));
        return Try(() => mount.Stop(first == MountAxis.Primary ? MountAxis.Secondary : MountAxis.Primary)) && firstTaken;
    }

    private bool Try(Action call)
    {
        try
        {
            call();
            return true;
        }
        catch (Exception ex)
        {
            Warn("stopping the mount failed", ex);
            return false;
        }
    }

    /// <param name="then">Runs under the lock when the call has returned while the connection was the same.</param>
    /// <param name="late">Runs instead when it was another one, with the one of the call.</param>
    private void StartCall(bool stops, Action call, Action then, Action<Connection> late = null)
    {
        Connection mine = connection;
        mine.Calls++;
        if (stops) mine.Stops++;
        startCall(() =>
        {
            call();
            lock (gate)
            {
                mine.Calls--;
                if (stops) mine.Stops--;
                if (mine == connection) then();
                else late?.Invoke(mine);
                Step();
                Monitor.PulseAll(gate);
            }
        });
    }

    private void Report()
    {
        SlewState state = current != null
            ? new SlewState(SlewPhase.Moving, current.Client, current.Number, current.Direction)
            : new SlewState(stopping == null && cutOff?.StoppedAt == null ? SlewPhase.Idle : SlewPhase.Stopping);
        if (state.Phase != SlewPhase.Stopping) stopped.TrySetResult(null);
        if (state == reported) return;
        reported = state;
        Changed?.Invoke(state);
    }

    private static TaskCompletionSource<ErrorInfo> Finished()
    {
        var finished = new TaskCompletionSource<ErrorInfo>();
        finished.SetResult(null);
        return finished;
    }

    private void Watch()
    {
        while (true)
        {
            Thread.Sleep(WatchInterval);
            lock (gate)
            {
                try
                {
                    if (Tick()) continue;
                }
                catch (Exception ex)
                {
                    // Nobody else would end the movement
                    Warn("watching the mount failed", ex);
                    continue;
                }
                watching = false;
                return;
            }
        }
    }

    private static void StartThread(Action action) => new Thread(() => action()) { IsBackground = true, Name = "v3 manual slewing" }.Start();
}
