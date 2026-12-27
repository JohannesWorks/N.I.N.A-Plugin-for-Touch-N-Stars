using System.Collections.Concurrent;
using TouchNStars.Server.V3.Core;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>Every state of manual slewing with a clock and a mount that do only what the test says.</summary>
public sealed class ManualSlewTests
{
    private sealed class FakeMount : ISlewableMount
    {
        public readonly List<string> Calls = new();
        public SlewableMountStatus Now = Connected;
        public Exception? StatusError;
        public Exception? MoveError;
        public Exception? StopError;
        public bool Moves;
        /// <summary>Runs while the driver has not returned yet.</summary>
        public Action? DuringMove;
        public Action? DuringStop;

        public bool TakesRate { get; set; } = true;
        public SlewableMountStatus Status => StatusError == null ? Now : throw StatusError;
        public bool IsMoving() => Moves;

        public void Move(MountAxis axis, int sign, double? rate)
        {
            Calls.Add(FormattableString.Invariant($"move {axis} {sign * (rate ?? 1)}"));
            DuringMove?.Invoke();
            if (MoveError != null) throw MoveError;
        }

        public void Stop(MountAxis axis)
        {
            Calls.Add($"stop {axis}");
            DuringStop?.Invoke();
            if (StopError != null) throw StopError;
        }

        public void AbortSlew() => Calls.Add("abort");
    }

    private static readonly SlewableMountStatus Connected = new(new object(), false, null, false, true, true);
    private static readonly string[] StopPrimaryFirst = ["stop Primary", "stop Secondary"];

    private readonly FakeMount mount = new();
    private readonly ManualTimeProvider clock = new();
    private readonly ConcurrentQueue<Action> calls = new();
    private readonly List<string> told = new();
    private readonly List<string> toldOther = new();
    private readonly List<string> failures = new();
    private readonly List<SlewState> states = new();
    private readonly List<string> log = new();
    private readonly ManualSlew slew;
    private readonly SlewClient client;
    private readonly SlewClient other;
    private bool connected = true;

    public ManualSlewTests()
    {
        slew = new ManualSlew(mount, log.Add, clock, calls.Enqueue, watches: false);
        slew.Changed += states.Add;
        slew.StopFailed += error => failures.Add(error.Code);
        client = new SlewClient(() => connected, (press, error) => told.Add($"{press} {error.Code}"));
        other = new SlewClient(() => true, (press, error) => toldOther.Add($"{press} {error.Code}"));
    }

    /// <summary>Lets the driver carry out what was asked of it, and what follows from that at once.</summary>
    private void RunCalls()
    {
        while (calls.TryDequeue(out Action? call)) call();
    }

    private void Pass(double seconds)
    {
        for (int i = 0; i < Math.Round(seconds * 10); i++)
        {
            clock.Advance(ManualSlew.WatchInterval);
            slew.Tick();
            RunCalls();
        }
    }

    private void Hold(double seconds, long press = 1)
    {
        for (double t = 0; t < seconds; t += 0.8)
        {
            slew.Hold(client, press);
            Pass(0.8);
        }
    }

    /// <summary>The client holds east, and only what happens from now on is recorded.</summary>
    private void Moving()
    {
        Assert.Null(slew.Move(client, 1, SlewDirection.East, 2));
        RunCalls();
        Assert.Equal(["move Primary 2"], mount.Calls);
        mount.Calls.Clear();
        states.Clear();
    }

    private void AssertIdle()
    {
        Assert.Equal(new SlewState(SlewPhase.Idle), slew.State);
        Assert.False(slew.Tick());
        Assert.Empty(calls);
    }

    /// <summary>It has told the clients and does nothing more, but knows of the movement when the mount is cut off.</summary>
    private void AssertGivenUp()
    {
        Assert.Equal(new SlewState(SlewPhase.Idle), slew.State);
        Assert.Equal(["mount.stopNotConfirmed"], failures);
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData("North", "move Secondary 1.5")]
    [InlineData("South", "move Secondary -1.5")]
    [InlineData("East", "move Primary 1.5")]
    [InlineData("West", "move Primary -1.5")]
    public void A_press_moves_one_axis_and_its_release_stops_both(string direction, string move)
    {
        Assert.Null(slew.Move(client, 1, Enum.Parse<SlewDirection>(direction), 1.5));
        RunCalls();
        Assert.Equal(new SlewState(SlewPhase.Moving, client, 1, Enum.Parse<SlewDirection>(direction)), slew.State);
        slew.Release(client, 1);
        Assert.Equal(new SlewState(SlewPhase.Stopping), slew.State);
        RunCalls();

        string axis = move.Split(' ')[1];
        Assert.Equal([move, $"stop {axis}", axis == "Primary" ? "stop Secondary" : "stop Primary"], mount.Calls);
        Pass(1);
        Assert.Equal(3, mount.Calls.Count);
        AssertIdle();
        Assert.Equal([SlewPhase.Moving, SlewPhase.Stopping, SlewPhase.Idle], states.Select(s => s.Phase));
        Assert.Empty(told);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0d)]
    [InlineData(-1d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void A_mount_that_takes_a_rate_refuses_any_other(double? rate)
    {
        Assert.Equal("request.invalid", slew.Move(client, 1, SlewDirection.East, rate)?.Code);
        AssertIdle();
    }

    [Fact]
    public void A_mount_with_a_chosen_rate_takes_none()
    {
        mount.TakesRate = false;
        Assert.Equal("request.invalid", slew.Move(client, 1, SlewDirection.East, 1)?.Code);
        AssertIdle();
        Assert.Null(slew.Move(client, 2, SlewDirection.West, null));
        RunCalls();
        Assert.Equal(["move Primary -1"], mount.Calls);
    }

    [Theory]
    [InlineData("mount.notConnected")]
    [InlineData("mount.parked")]
    [InlineData("mount.slewing")]
    [InlineData("mount.cannotMove")]
    [InlineData("server.unexpected")]
    public void A_mount_that_must_not_be_moved_is_left_alone(string code)
    {
        SetObstacle(code);
        if (code == "mount.cannotMove") mount.Now = mount.Now with { CanMovePrimary = false };
        Assert.Equal(code, slew.Move(client, 1, SlewDirection.East, 1)?.Code);
        RunCalls();
        Assert.Empty(mount.Calls);
        AssertIdle();
    }

    private void SetObstacle(string code)
    {
        if (code == "mount.notConnected") mount.Now = default;
        if (code == "mount.parked") mount.Now = mount.Now with { AtPark = true };
        if (code == "mount.slewing") mount.Now = mount.Now with { Target = new object() };
        if (code == "server.unexpected") mount.StatusError = new InvalidOperationException("driver gone");
    }

    [Fact]
    public void The_axis_that_can_be_moved_is_moved_although_the_other_cannot()
    {
        mount.Now = mount.Now with { CanMoveSecondary = false };
        Assert.Null(slew.Move(client, 1, SlewDirection.East, 1));
        Assert.Equal("mount.cannotMove", slew.Move(client, 2, SlewDirection.North, 1)?.Code);
    }

    [Fact]
    public void A_mount_that_somebody_else_moves_is_neither_moved_nor_stopped()
    {
        mount.Moves = true;
        Assert.Null(slew.Move(client, 1, SlewDirection.East, 1));
        RunCalls();
        Assert.Equal(["1 mount.slewing"], told);
        Assert.Empty(mount.Calls);
        AssertIdle();
    }

    [Fact]
    public void A_held_press_moves_on_without_another_call()
    {
        Moving();
        Hold(20);
        Assert.Empty(mount.Calls);
        Assert.Equal(SlewPhase.Moving, slew.State.Phase);
    }

    [Fact]
    public void Silence_ends_the_movement()
    {
        Moving();
        Pass(2);
        Assert.Empty(mount.Calls);
        Pass(0.1);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        Assert.Equal(["1 mount.holdTimeout"], told);
        slew.Hold(client, 1);
        slew.Move(client, 1, SlewDirection.East, 2);
        Pass(1);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        AssertIdle();
    }

    [Fact]
    public void Only_the_client_that_steers_can_hold_its_press()
    {
        Moving();
        for (int i = 0; i < 3; i++)
        {
            slew.Hold(other, 1);
            slew.Hold(client, 2);
            Pass(0.8);
        }
        Assert.Equal(["1 mount.holdTimeout"], told);
    }

    [Fact]
    public void A_repeated_move_does_not_hold_the_press()
    {
        Moving();
        for (int i = 0; i < 3; i++)
        {
            Assert.Null(slew.Move(client, 1, SlewDirection.East, 2));
            Pass(0.8);
        }
        Assert.Equal(["1 mount.holdTimeout"], told);
    }

    [Fact]
    public void A_lost_connection_ends_the_movement_at_the_next_look()
    {
        Moving();
        connected = false;
        Pass(0.1);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
    }

    [Fact]
    public void A_client_that_leaves_ends_its_movement_and_cannot_start_another()
    {
        Moving();
        slew.Leave(client);
        RunCalls();
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        slew.Move(client, 2, SlewDirection.West, 2);
        Pass(1);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        AssertIdle();
    }

    [Theory]
    [InlineData("mount.parked")]
    [InlineData("mount.slewing")]
    [InlineData("mount.notConnected")]
    [InlineData("server.unexpected")]
    public void What_happens_to_the_mount_ends_the_movement(string code)
    {
        Moving();
        SetObstacle(code);
        Pass(0.1);
        Assert.Equal([$"1 {code}"], told);
        // A parked mount stands; the driver of one that NINA has lost may still hear a last stop
        Pass(5);
        Assert.Equal(code == "mount.parked" ? [] : StopPrimaryFirst, mount.Calls);
    }

    [Fact]
    public void A_change_of_direction_stops_first_and_then_moves()
    {
        Moving();
        // The mount still brakes, which must not count as somebody else's movement
        mount.Moves = true;
        Assert.Null(slew.Move(client, 2, SlewDirection.West, 2));
        RunCalls();
        Assert.Equal(["stop Primary", "stop Secondary", "move Primary -2"], mount.Calls);
        Hold(5, press: 2);
        Assert.Equal(3, mount.Calls.Count);
        Assert.Equal(new SlewState(SlewPhase.Moving, client, 2, SlewDirection.West), slew.State);
        Assert.Empty(told);
    }

    [Fact]
    public void Several_changes_of_direction_leave_only_the_last_one()
    {
        Moving();
        slew.Move(client, 2, SlewDirection.West, 2);
        slew.Move(client, 3, SlewDirection.North, 2);
        slew.Move(client, 4, SlewDirection.South, 2);
        RunCalls();
        Assert.Equal(["stop Primary", "stop Secondary", "move Secondary -2"], mount.Calls);
    }

    [Fact]
    public void A_press_waits_for_a_stop_the_driver_has_not_finished()
    {
        Moving();
        slew.Release(client, 1);
        mount.DuringStop = () =>
        {
            mount.DuringStop = null;
            slew.Move(client, 2, SlewDirection.West, 2);
            slew.Tick();
            Assert.Empty(calls);
        };
        RunCalls();
        Assert.Equal(["stop Primary", "stop Secondary", "move Primary -2"], mount.Calls);
    }

    [Fact]
    public void A_refused_change_of_direction_ends_the_movement()
    {
        Moving();
        Assert.Equal("request.invalid", slew.Move(client, 2, SlewDirection.West, 0)?.Code);
        RunCalls();
        Assert.Equal(StopPrimaryFirst, mount.Calls);
    }

    [Fact]
    public void A_stop_does_not_wait_for_a_move_that_blocks_and_is_sent_again_after_it()
    {
        mount.DuringMove = () =>
        {
            mount.Calls.Clear();
            slew.Release(client, 1);
            RunCalls();
            Assert.Equal(StopPrimaryFirst, mount.Calls);
            Pass(0.6);
            Assert.Equal(StopPrimaryFirst, mount.Calls);
            Assert.Equal(SlewPhase.Stopping, slew.State.Phase);
            mount.Calls.Clear();
        };
        slew.Move(client, 1, SlewDirection.East, 1);
        RunCalls();
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        Pass(1);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        AssertIdle();
    }

    [Fact]
    public void A_new_press_waits_until_a_blocking_move_has_returned()
    {
        mount.DuringMove = () =>
        {
            mount.DuringMove = null;
            slew.Move(client, 2, SlewDirection.West, 1);
            slew.Hold(client, 2);
            RunCalls();
            Pass(1);
            Assert.DoesNotContain("move Primary -1", mount.Calls);
            mount.Calls.Clear();
        };
        slew.Move(client, 1, SlewDirection.East, 1);
        RunCalls();
        Assert.Equal(["stop Primary", "stop Secondary", "move Primary -1"], mount.Calls);
    }

    [Fact]
    public void A_press_released_before_the_driver_was_asked_moves_nothing()
    {
        slew.Move(client, 1, SlewDirection.East, 1);
        slew.Release(client, 1);
        RunCalls();
        Assert.Empty(mount.Calls);
        AssertIdle();
    }

    [Fact]
    public void A_stop_pressed_before_the_driver_was_asked_is_sent()
    {
        mount.Moves = true;
        slew.Move(client, 1, SlewDirection.East, 1);
        slew.Stop(client, 1);
        RunCalls();
        Assert.DoesNotContain("move Primary 1", mount.Calls);
        Assert.Contains("abort", mount.Calls);
    }

    [Fact]
    public void A_stop_the_driver_refuses_is_sent_for_a_while_and_then_reported()
    {
        Moving();
        mount.StopError = new InvalidOperationException("no answer");
        slew.Release(client, 1);
        RunCalls();
        // Both axes, although the first one failed
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        Pass(14);
        Assert.InRange(mount.Calls.Count, 40, 60);
        // The same message only once, not dozens of times
        Assert.Single(log);
        Assert.Empty(failures);
        Pass(2);
        AssertGivenUp();
        Assert.DoesNotContain("abort", mount.Calls);
    }

    [Fact]
    public void A_stop_the_driver_takes_in_the_end_is_not_sent_again()
    {
        Moving();
        mount.StopError = new InvalidOperationException("no answer");
        slew.Release(client, 1);
        Pass(3);
        mount.StopError = null;
        mount.Calls.Clear();
        Pass(0.6);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        Pass(1);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        AssertIdle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_refused_stop_is_not_sent_into_another_movement(bool parks)
    {
        Moving();
        mount.StopError = new InvalidOperationException("no answer");
        slew.Release(client, 1);
        RunCalls();
        mount.Now = parks ? mount.Now with { ParksOrHomes = true } : mount.Now with { Target = new object() };
        Pass(20);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        AssertIdle();
    }

    [Fact]
    public void A_press_does_not_start_while_the_stop_before_it_fails()
    {
        Moving();
        mount.StopError = new InvalidOperationException("no answer");
        slew.Move(client, 2, SlewDirection.West, 2);
        RunCalls();
        Pass(1);
        Assert.DoesNotContain("move Primary -2", mount.Calls);
    }

    [Fact]
    public void A_failed_move_is_reported_and_stopped_but_not_repeated()
    {
        mount.MoveError = new InvalidOperationException("no answer");
        slew.Move(client, 1, SlewDirection.East, 1);
        RunCalls();
        Assert.Equal(["1 mount.moveFailed"], told);
        Hold(5);
        Assert.Equal(["move Primary 1", "stop Primary", "stop Secondary"], mount.Calls);
        AssertIdle();
    }

    [Fact]
    public void A_mount_that_goes_on_moving_is_stopped_twice_more_soon_and_reported_but_never_aborted()
    {
        Moving();
        mount.Moves = true;
        slew.Release(client, 1);
        RunCalls();
        Pass(0.9);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        Pass(2.5);
        Assert.Equal([.. StopPrimaryFirst, .. StopPrimaryFirst, .. StopPrimaryFirst], mount.Calls);
        Pass(11);
        Assert.Empty(failures);
        Assert.Equal(SlewPhase.Stopping, slew.State.Phase);
        Pass(60);
        Assert.Equal(6, mount.Calls.Count);
        AssertGivenUp();
    }

    [Fact]
    public void A_mount_that_brakes_for_a_while_is_not_reported()
    {
        Moving();
        mount.Moves = true;
        slew.Release(client, 1);
        Pass(4);
        Assert.Equal(SlewPhase.Stopping, slew.State.Phase);
        mount.Moves = false;
        Pass(0.6);
        AssertIdle();
        Assert.Empty(failures);
    }

    /// <summary>The mount still reports a movement when the other one begins, as INDI does for 3 s after every release.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Another_movement_after_the_release_is_left_alone(bool parks)
    {
        Moving();
        mount.Moves = true;
        slew.Release(client, 1);
        Pass(0.5);
        mount.Now = parks ? mount.Now with { ParksOrHomes = true } : mount.Now with { Target = new object() };
        Pass(30);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        Assert.Empty(failures);
        AssertIdle();
        // Nor is it taken for the braking of the last press
        Assert.Equal("mount.slewing", slew.Move(client, 2, SlewDirection.East, 1)?.Code);
        RunCalls();
        Assert.Equal(StopPrimaryFirst, mount.Calls);
    }

    [Fact]
    public void A_park_during_the_press_ends_it_and_is_left_alone()
    {
        Moving();
        mount.Now = mount.Now with { ParksOrHomes = true };
        mount.Moves = true;
        Pass(30);
        Assert.Equal(["1 mount.slewing"], told);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        AssertIdle();
    }

    [Fact]
    public void A_park_that_has_not_begun_to_move_refuses_a_press()
    {
        mount.Now = mount.Now with { ParksOrHomes = true };
        Assert.Equal("mount.slewing", slew.Move(client, 1, SlewDirection.East, 1)?.Code);
        RunCalls();
        Assert.Empty(mount.Calls);
        AssertIdle();
    }

    /// <summary>The driver blocks in the move, the stop goes out before it and the move takes effect last.</summary>
    [Theory]
    [InlineData("slew after the release")]
    [InlineData("park after the release")]
    [InlineData("slew during the press")]
    public void A_late_move_is_stopped_once_whatever_NINA_has_begun_since(string what)
    {
        mount.DuringMove = () =>
        {
            mount.DuringMove = null;
            if (what == "slew during the press") mount.Now = mount.Now with { Target = new object() };
            else slew.Release(client, 1);
            Pass(0.3);
            mount.Now = what == "park after the release" ? mount.Now with { ParksOrHomes = true } : mount.Now with { Target = new object() };
            mount.Moves = true;
            Pass(1);
            Assert.Equal(["move Primary 1", .. StopPrimaryFirst], mount.Calls);
            mount.Calls.Clear();
        };
        slew.Move(client, 1, SlewDirection.East, 1);
        RunCalls();
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        Pass(20);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        AssertIdle();
    }

    private static readonly SlewableMountStatus WithId = Connected with { DeviceId = "mount" };

    /// <summary>Holds east until the mount is disconnected for a while.</summary>
    private void CutOff(double seconds)
    {
        mount.Now = WithId;
        Moving();
        mount.Moves = true;
        mount.Now = default;
        Pass(seconds);
        mount.Calls.Clear();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void A_mount_that_was_cut_off_is_stopped_once_when_it_is_back(bool sameObject, bool stops)
    {
        CutOff(30);
        mount.Now = sameObject ? WithId : WithId with { Device = new object() };
        if (stops) mount.DuringStop = () => mount.Moves = false;
        Pass(1);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        Assert.Empty(failures);
        Assert.Equal(stops ? SlewPhase.Idle : SlewPhase.Stopping, slew.State.Phase);
        Pass(30);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        Assert.Equal(stops ? [] : ["mount.stopNotConfirmed"], failures);
        AssertIdle();
    }

    [Fact]
    public void A_mount_that_was_cut_off_may_report_its_movement_a_little_late()
    {
        CutOff(1);
        mount.Moves = false;
        mount.Now = WithId;
        Pass(3);
        Assert.Empty(mount.Calls);
        mount.Moves = true;
        Pass(1);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
    }

    [Fact]
    public void A_mount_that_reports_the_end_of_its_movement_late_is_no_reason_to_warn()
    {
        CutOff(1);
        mount.Now = WithId;
        Pass(4);
        mount.Moves = false;
        Pass(30);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        Assert.Empty(failures);
        AssertIdle();
    }

    [Theory]
    [InlineData("target")]
    [InlineData("park")]
    [InlineData("parked")]
    [InlineData("standing")]
    [InlineData("too late")]
    public void A_mount_that_is_back_is_left_alone(string why)
    {
        CutOff(why == "too late" ? 61 : 10);
        mount.Now = why switch
        {
            "target" => WithId with { Target = new object() },
            "park" => WithId with { ParksOrHomes = true },
            "parked" => WithId with { AtPark = true },
            _ => WithId
        };
        if (why == "standing") mount.Moves = false;
        Pass(10);
        // Nor when it moves later for another reason
        mount.Now = WithId;
        mount.Moves = true;
        Pass(10);
        Assert.Empty(mount.Calls);
        Assert.Empty(failures);
        AssertIdle();
    }

    [Fact]
    public void Another_mount_is_not_stopped_but_the_clients_are_told()
    {
        CutOff(10);
        mount.Now = Connected with { Device = new object(), DeviceId = "other" };
        Pass(10);
        Assert.Empty(mount.Calls);
        Assert.Equal(["mount.stopNotConfirmed"], failures);
        AssertIdle();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(30)]
    public void A_mount_that_is_cut_off_before_its_stop_was_confirmed_is_stopped_when_it_is_back(double after)
    {
        mount.Now = WithId;
        Moving();
        mount.Moves = true;
        slew.Release(client, 1);
        Pass(after);
        mount.Now = default;
        Pass(1);
        mount.Calls.Clear();
        mount.Now = WithId;
        Pass(1);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
    }

    [Fact]
    public void A_press_on_a_mount_that_is_back_and_stands_works()
    {
        CutOff(1);
        mount.Moves = false;
        mount.Now = WithId;
        Pass(0.1);
        Assert.Null(slew.Move(client, 2, SlewDirection.West, 1));
        Pass(0.5);
        mount.Moves = true;
        Hold(8, press: 2);
        Assert.Equal(["move Primary -1"], mount.Calls);
    }

    [Theory]
    [InlineData("mount", false, true)]
    [InlineData("mount", true, false)]
    [InlineData("other", false, false)]
    public void A_move_that_returns_after_a_reconnect_is_stopped_once(string id, bool slews, bool isStopped)
    {
        mount.Now = WithId;
        mount.DuringMove = () =>
        {
            mount.DuringMove = null;
            slew.Release(client, 1);
            RunCalls();
            mount.Now = default;
            Pass(1);
            mount.Now = WithId with { Device = new object(), DeviceId = id, Target = slews ? new object() : null };
            Pass(20);
            mount.Calls.Clear();
            mount.Moves = true;
        };
        slew.Move(client, 1, SlewDirection.East, 1);
        RunCalls();
        Pass(30);
        Assert.Equal(isStopped ? StopPrimaryFirst : [], mount.Calls);
        // It goes on moving here, and into a slew of NINA nothing is sent
        Assert.Contains("mount.stopNotConfirmed", failures);
        AssertIdle();
    }

    [Fact]
    public void Messages_that_arrive_in_the_wrong_order_move_nothing()
    {
        slew.Release(client, 5);
        Assert.Null(slew.Move(client, 5, SlewDirection.East, 1));
        Assert.Null(slew.Move(client, 4, SlewDirection.East, 1));
        slew.Hold(client, 5);
        RunCalls();
        Assert.Empty(mount.Calls);
        Assert.Null(slew.Move(client, 6, SlewDirection.East, 1));
        slew.Release(client, 5);
        RunCalls();
        Assert.Equal(["move Primary 1"], mount.Calls);
        slew.Release(client, 6);
        Assert.Null(slew.Move(client, 9, SlewDirection.East, 1));
        Assert.Null(slew.Move(client, 8, SlewDirection.West, 1));
        RunCalls();
        Assert.DoesNotContain("move Primary -1", mount.Calls);
        Assert.Equal(SlewPhase.Moving, slew.State.Phase);
    }

    [Fact]
    public void Another_client_may_not_steer_nor_end_the_press_but_stop()
    {
        Moving();
        Assert.Equal("mount.busy", slew.Move(other, 1, SlewDirection.North, 1)?.Code);
        slew.Release(other, 1);
        slew.Leave(other);
        RunCalls();
        Assert.Empty(mount.Calls);
        Assert.Equal(client, slew.State.Client);

        Assert.Null(slew.Stop(other, 2));
        RunCalls();
        slew.Hold(client, 1);
        slew.Move(client, 1, SlewDirection.East, 1);
        Pass(1);
        Assert.Equal(["abort", .. StopPrimaryFirst], mount.Calls);
        AssertIdle();
    }

    [Fact]
    public void Another_client_may_steer_once_the_first_has_released()
    {
        Moving();
        slew.Release(client, 1);
        Assert.Null(slew.Move(other, 1, SlewDirection.North, 1));
        RunCalls();
        Assert.Equal(["stop Primary", "stop Secondary", "move Secondary 1"], mount.Calls);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Stop_aborts_first_whatever_the_mount_reports(bool hasTarget, bool moves)
    {
        if (hasTarget) mount.Now = mount.Now with { Target = new object() };
        mount.Moves = moves;
        Assert.Null(slew.Stop(client, null));
        RunCalls();
        Assert.Equal(["abort", "stop Primary", "stop Secondary"], mount.Calls);
        // Until it stands, although it is not our movement; but only one abort
        Pass(4);
        Assert.Equal(moves ? 7 : 3, mount.Calls.Count);
        Assert.Single(mount.Calls, "abort");
        mount.Now = mount.Now with { Target = null };
        mount.Moves = false;
        Pass(1);
        AssertIdle();
    }

    [Fact]
    public void Stop_during_a_press_aborts_and_then_stops_the_moved_axis_first()
    {
        slew.Move(client, 1, SlewDirection.North, 1);
        RunCalls();
        mount.Calls.Clear();
        slew.Stop(client, 1);
        RunCalls();
        Assert.Equal(["abort", "stop Secondary", "stop Primary"], mount.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_slew_that_starts_after_the_stop_is_left_alone(bool parks)
    {
        mount.Now = mount.Now with { Target = new object(), ParksOrHomes = parks };
        mount.Moves = true;
        slew.Stop(client, null);
        Pass(0.2);
        // NINA has ended the old one and starts the next while the mount still moves
        mount.Now = mount.Now with { Target = null, ParksOrHomes = false };
        Pass(0.4);
        mount.Now = parks ? mount.Now with { ParksOrHomes = true } : mount.Now with { Target = new object() };
        Pass(30);
        Assert.Equal(["abort", "stop Primary", "stop Secondary"], mount.Calls);
        Assert.Empty(failures);
        AssertIdle();
    }

    [Fact]
    public void A_slew_that_replaces_the_stopped_one_at_once_is_left_alone()
    {
        mount.Now = mount.Now with { Target = new object() };
        mount.Moves = true;
        slew.Stop(client, null);
        mount.Now = mount.Now with { Target = new object() };
        RunCalls();
        Pass(5);
        Assert.Equal(["abort"], mount.Calls);
        AssertIdle();
    }

    [Fact]
    public void Every_stop_aborts_anew()
    {
        Moving();
        mount.Moves = true;
        for (int i = 0; i < 3; i++)
        {
            Assert.Null(slew.Stop(client, 1));
            RunCalls();
        }
        Assert.Equal(3, mount.Calls.Count(call => call == "abort"));
    }

    [Fact]
    public void The_axes_do_not_wait_long_for_an_abort_that_hangs()
    {
        mount.Moves = true;
        slew.Stop(client, null);
        Assert.True(calls.TryDequeue(out Action? abort));
        Pass(0.4);
        Assert.Empty(mount.Calls);
        Pass(0.2);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        abort!();
        RunCalls();
        Assert.Equal([.. StopPrimaryFirst, "abort"], mount.Calls);
    }

    /// <summary>Lets time pass while the driver returns from nothing.</summary>
    private void Hang(double seconds)
    {
        for (int i = 0; i < Math.Round(seconds * 10); i++)
        {
            clock.Advance(ManualSlew.WatchInterval);
            slew.Tick();
        }
    }

    [Fact]
    public void A_stop_the_driver_does_not_return_from_is_sent_twice_more_soon()
    {
        Moving();
        mount.Moves = true;
        slew.Release(client, 1);
        Assert.Single(calls);
        Hang(0.9);
        Assert.Single(calls);
        Hang(0.1);
        Assert.Equal(2, calls.Count);
        Hang(1);
        Assert.Equal(3, calls.Count);
        Hang(5);
        Assert.Equal(3, calls.Count);

        // A client can still stop
        Assert.Null(slew.Stop(client, null));
        Assert.Equal(4, calls.Count);
        mount.Moves = false;
        RunCalls();
        Assert.Contains("abort", mount.Calls);
        Pass(1);
        AssertIdle();
    }

    [Fact]
    public void One_that_hangs_does_not_hold_up_the_repeats_when_the_next_one_returns()
    {
        Moving();
        mount.Moves = true;
        slew.Release(client, 1);
        Assert.True(calls.TryDequeue(out Action? hanging));
        Pass(1);
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        Pass(1);
        Assert.Equal([.. StopPrimaryFirst, .. StopPrimaryFirst], mount.Calls);
        Pass(3);
        Assert.Equal(4, mount.Calls.Count);
        mount.Moves = false;
        hanging!();
        Pass(1);
        AssertIdle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_stop_that_hangs_is_not_repeated_into_another_movement(bool parks)
    {
        Moving();
        slew.Release(client, 1);
        Assert.True(calls.TryDequeue(out _));
        mount.Now = parks ? mount.Now with { ParksOrHomes = true } : mount.Now with { Target = new object() };
        Pass(3);
        Assert.Empty(mount.Calls);
    }

    [Fact]
    public void Stop_works_when_the_state_cannot_be_read()
    {
        mount.StatusError = new InvalidOperationException("driver gone");
        Assert.Null(slew.Stop(client, 1));
        RunCalls();
        Assert.Equal(["abort", "stop Primary", "stop Secondary"], mount.Calls);
    }

    [Fact]
    public void Stop_of_a_missing_or_parked_mount()
    {
        mount.Now = default;
        Assert.Equal("mount.notConnected", slew.Stop(client, 1)?.Code);
        AssertIdle();
        // NINA may not know yet that it is no longer parked, so it is aborted all the same
        mount.Now = Connected with { AtPark = true };
        Assert.Null(slew.Stop(client, 2));
        RunCalls();
        Assert.Equal(["abort"], mount.Calls);
        AssertIdle();
    }

    [Fact]
    public void A_stop_that_cannot_be_sent_is_an_error_and_a_press_that_cannot_ends()
    {
        mount.Moves = true;
        for (int i = 0; i < ManualSlew.MaximumStopCalls; i++) Assert.Null(slew.Stop(client, null));
        Assert.Equal("mount.stopFailed", slew.Stop(client, null)?.Code);
        Assert.Equal(ManualSlew.MaximumStopCalls, calls.Count);

        Assert.Null(slew.Move(client, 1, SlewDirection.East, 1));
        for (int i = 0; i < 25; i++)
        {
            clock.Advance(ManualSlew.WatchInterval);
            slew.Hold(client, 1);
            slew.Tick();
        }
        Assert.Equal(["1 mount.moveFailed"], told);
        RunCalls();
        Assert.DoesNotContain("move Primary 1", mount.Calls);
    }

    [Fact]
    public void Calls_that_hang_are_forgotten_with_their_device()
    {
        for (int i = 0; i < ManualSlew.MaximumStopCalls; i++) slew.Stop(client, null);
        Action[] hanging = calls.ToArray();
        calls.Clear();
        mount.Now = default;
        Pass(0.1);
        AssertIdle();
        mount.Calls.Clear();
        mount.Now = Connected with { Device = new object() };

        Assert.Null(slew.Stop(client, null));
        RunCalls();
        Assert.Equal(["abort", "stop Primary", "stop Secondary"], mount.Calls);
        Pass(1);
        Assert.Null(slew.Move(client, 1, SlewDirection.East, 1));
        RunCalls();
        mount.Calls.Clear();
        // When they return after all, they change nothing
        foreach (Action call in hanging) call();
        mount.Calls.Clear();
        Hold(3);
        Assert.Empty(mount.Calls);
        Assert.Equal(SlewPhase.Moving, slew.State.Phase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_move_that_hangs_sends_no_stops_to_the_next_connection(bool seesTheGap)
    {
        mount.DuringMove = () =>
        {
            mount.DuringMove = null;
            slew.Release(client, 1);
            RunCalls();
            if (seesTheGap)
            {
                mount.Now = default;
                Pass(10);
            }
            mount.Now = Connected with { Device = new object(), Target = new object() };
            mount.Moves = true;
            mount.Calls.Clear();
            Pass(60);
            Assert.Empty(mount.Calls);
        };
        slew.Move(client, 1, SlewDirection.East, 1);
        RunCalls();
        Pass(5);
        Assert.Empty(mount.Calls);
        AssertIdle();
    }

    [Fact]
    public void A_late_move_is_stopped_even_after_the_stop_was_given_up()
    {
        mount.DuringMove = () =>
        {
            mount.DuringMove = null;
            slew.Release(client, 1);
            Pass(20);
            Assert.Equal(["mount.stopNotConfirmed"], failures);
            mount.Calls.Clear();
        };
        slew.Move(client, 1, SlewDirection.East, 1);
        RunCalls();
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        Pass(1);
        AssertIdle();
    }

    /// <summary>With its own threads and clock.</summary>
    [Fact]
    public async Task Axes_that_take_long_to_stop_do_not_delay_the_abort()
    {
        using var blocked = new ManualResetEventSlim();
        mount.DuringStop = () => blocked.Wait(TimeSpan.FromSeconds(30));
        using var real = new ManualSlew(mount, _ => { });
        real.Move(client, 1, SlewDirection.East, 1);
        while (mount.Calls.Count == 0) await Task.Delay(5);
        real.Release(client, 1);
        while (mount.Calls.Count == 1) await Task.Delay(5);
        real.Stop(client, null);
        for (int i = 0; i < 200 && !mount.Calls.ToArray().Contains("abort"); i++) await Task.Delay(5);
        Assert.Equal("abort", mount.Calls[2]);
        blocked.Set();
    }

    [Fact]
    public async Task Dispose_stops_and_nobody_can_start_again()
    {
        Moving();
        Task disposing = Task.Run(slew.Dispose);
        while (true)
        {
            if (!calls.IsEmpty) break;
            await Task.Delay(5);
        }
        Assert.False(disposing.IsCompleted);
        RunCalls();
        await disposing.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(StopPrimaryFirst, mount.Calls);
        Assert.NotNull(slew.Move(client, 2, SlewDirection.East, 1));
    }

    [Fact]
    public async Task Dispose_does_not_wait_forever()
    {
        Moving();
        await Task.Run(slew.Dispose).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Dispose_does_not_wait_for_a_mount_that_is_gone()
    {
        Moving();
        mount.Now = default;
        long start = Environment.TickCount64;
        slew.Dispose();
        Assert.InRange(Environment.TickCount64 - start, 0, 1000);
    }

    /// <summary>With its own threads and clock.</summary>
    [Fact]
    public async Task A_blocked_driver_does_not_delay_the_stop()
    {
        using var blocked = new ManualResetEventSlim();
        var stopped = new TaskCompletionSource();
        mount.DuringMove = () => blocked.Wait(TimeSpan.FromSeconds(30));
        mount.DuringStop = () => stopped.TrySetResult();
        using var real = new ManualSlew(mount, _ => { });
        real.Move(client, 1, SlewDirection.East, 1);
        while (mount.Calls.Count == 0) await Task.Delay(5);
        real.Release(client, 1);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(1));
        blocked.Set();
    }

    [Fact]
    public async Task The_watch_ends_a_silent_press_and_is_there_again_for_the_next()
    {
        using var real = new ManualSlew(mount, _ => { });
        for (int press = 1; press <= 2; press++)
        {
            long start = Environment.TickCount64;
            real.Move(client, press, SlewDirection.East, 1);
            while (real.State.Phase != SlewPhase.Idle && Environment.TickCount64 - start < 10000) await Task.Delay(20);
            Assert.InRange(Environment.TickCount64 - start, 2000, 5000);
            Assert.Equal(press, told.Count);
            // Until the thread of the first press has ended
            await Task.Delay(500);
        }
    }
}
