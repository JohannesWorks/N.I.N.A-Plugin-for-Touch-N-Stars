using System.Text.Json.Nodes;
using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Equipment.Interfaces;
using NINA.PlateSolving;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>Slews, park and home over HTTP, and that the stop ends each of them in every state.</summary>
[Collection(HostCollection.Name)]
public class MountApiTests : IAsyncLifetime
{
    private RigApi api = null!;
    private FakeMount mount = null!;
    private readonly ManualTimeProvider clock = new();
    private readonly ManualTimeProvider jobsClock = new();
    private readonly SlewClient hand = new(() => true, (_, _) => { });
    private FakeRig Rig => api.Rig;

    public async Task InitializeAsync()
    {
        api = await RigApi.StartAsync(mountTime: clock, jobsTime: jobsClock);
        mount = new FakeMount(Rig);
    }

    public async Task DisposeAsync()
    {
        await api.DisposeAsync();
        // The next test would find it at work
        await RigApi.Until(() => !StoppableWork.MountMove.IsRunning && !StoppableWork.Centering.IsRunning);
    }

    private static JsonObject Target(double ra = 83.8, double dec = -5.4, bool center = false, double? angle = null)
    {
        var body = new JsonObject { ["rightAscension"] = ra, ["declination"] = dec, ["center"] = center };
        if (angle != null) body["positionAngle"] = angle;
        return body;
    }

    private static JsonObject? BodyOf(string command) => command == "slew" ? Target() : null;

    /// <summary>Lets the time of the stop pass until something has happened.</summary>
    private async Task PassUntil(Func<Task<bool>> condition, double secondsPerLook = 0.1)
    {
        await RigApi.Until(async () =>
        {
            clock.Advance(TimeSpan.FromSeconds(secondsPerLook));
            return await condition();
        });
    }

    private async Task<T> Pass<T>(Task<T> task)
    {
        await PassUntil(() => Task.FromResult(task.IsCompleted));
        return await task;
    }

    private Task<(int Status, JsonNode Body)> Stop() => Pass(api.Post("mount/stop"));

    private Task<JsonNode> Ended(string id) => Pass(api.Ended(id));

    /// <summary>A driver that goes on until it is canceled, as NINA waits for it.</summary>
    private static Task UntilCanceled(CancellationToken token) => Task.Delay(Timeout.Infinite, token);

    /// <summary>The command as a job that has reached the driver.</summary>
    private async Task<string> Under_way(string command)
    {
        mount.Travel ??= UntilCanceled;
        if (command == "unpark") mount.Parked = Rig.Mount.Info.AtPark = true;
        string id = await api.StartJob($"mount/{command}", BodyOf(command));
        await RigApi.Until(() => mount.Moving);
        return id;
    }

    public static IEnumerable<object[]> Fixtures => ContractCommands.Of("mount");

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task The_commands_match_the_fixtures(string name) => await Pass(Answered(name));

    private async Task<bool> Answered(string name)
    {
        await ContractCommands.AssertAnswer(api, name);
        return true;
    }

    [Fact]
    public async Task A_slew_goes_to_the_place_of_J2000_in_degrees()
    {
        string id = await Under_way("slew");
        Assert.Equal("""{"step":"slewing"}""", (await api.Job(id))["progress"]!.ToJsonString());
        mount.Travel = null;
        await Stop();
        mount.Calls.Clear();
        RigApi.AssertSucceeded(await api.RunJob("mount/slew", Target(360, 90)));
        Assert.Equal(["slew 0 90 J2000"], mount.Movements);
    }

    [Theory]
    [InlineData("""{"declination":1,"center":false}""")]
    [InlineData("""{"rightAscension":1,"center":false}""")]
    [InlineData("""{"rightAscension":1,"declination":1}""")]
    [InlineData("""{"rightAscension":"NaN","declination":1,"center":false}""")]
    [InlineData("""{"rightAscension":1,"declination":"NaN","center":false}""")]
    [InlineData("""{"rightAscension":-0.1,"declination":1,"center":false}""")]
    [InlineData("""{"rightAscension":360.1,"declination":1,"center":false}""")]
    [InlineData("""{"rightAscension":1,"declination":90.1,"center":false}""")]
    [InlineData("""{"rightAscension":1,"declination":-90.1,"center":false}""")]
    [InlineData("""{"rightAscension":1,"declination":1,"center":true,"positionAngle":361}""")]
    [InlineData("""{"rightAscension":1,"declination":1,"center":false,"positionAngle":10}""")]
    public async Task A_target_that_makes_no_sense_is_refused(string body)
    {
        RigApi.AssertError(await api.Post("mount/slew", JsonNode.Parse(body)!.AsObject()), 400, "request.invalid");
        Assert.Empty(mount.Calls);
    }

    // What must not be moved

    [Theory]
    [InlineData("slew")]
    [InlineData("park")]
    [InlineData("unpark")]
    [InlineData("home")]
    [InlineData("sync")]
    [InlineData("set-park-position")]
    public async Task Without_a_mount_nothing_is_sent(string command)
    {
        Rig.Mount.Use(false);
        RigApi.AssertError(await api.Post($"mount/{command}", command is "slew" ? Target() : command is "sync" ? new() { ["rightAscension"] = 1, ["declination"] = 1 } : null), 409, "mount.notConnected");
        Assert.Empty(mount.Calls);
    }

    [Theory]
    [InlineData("slew")]
    [InlineData("home")]
    [InlineData("sync")]
    [InlineData("set-park-position")]
    public async Task A_parked_mount_stays_parked(string command)
    {
        mount.Parked = Rig.Mount.Info.AtPark = true;
        RigApi.AssertError(await api.Post($"mount/{command}", command is "slew" ? Target() : command is "sync" ? new() { ["rightAscension"] = 1, ["declination"] = 1 } : null), 409, "mount.parked");
        Assert.Empty(mount.Calls);
    }

    [Theory]
    [InlineData("slew")]
    [InlineData("park")]
    [InlineData("home")]
    public async Task What_moves_for_another_reason_is_not_sent_elsewhere(string command)
    {
        // By the hand controller: only the driver knows
        mount.Moving = true;
        ContractCommands.AssertError(await api.Post($"mount/{command}", BodyOf(command)), 409, "mount.slewing");
        // NINA slews and the driver does not say so yet
        mount.Moving = false;
        mount.Target = FakeRig.Position(1, 1);
        RigApi.AssertError(await api.Post($"mount/{command}", BodyOf(command)), 409, "mount.slewing");
        Assert.Empty(mount.Calls);
    }

    [Theory]
    [InlineData("slew")]
    [InlineData("park")]
    [InlineData("unpark")]
    [InlineData("home")]
    public async Task While_the_rig_is_busy_the_mount_stays_where_it_is(string command)
    {
        api.BusyReason = "The end-of-night shutdown is running";
        if (command == "unpark") mount.Parked = Rig.Mount.Info.AtPark = true;
        RigApi.AssertError(await api.Post($"mount/{command}", BodyOf(command)), 409, "mount.busy", api.BusyReason);
        Assert.Empty(mount.Calls);
    }

    [Theory]
    [InlineData("slew", "CanSlew")]
    [InlineData("home", "CanFindHome")]
    [InlineData("set-park-position", "CanSetPark")]
    public async Task What_the_mount_cannot_do_is_refused(string command, string ability)
    {
        Rig.Mount.Info.GetType().GetProperty(ability)!.SetValue(Rig.Mount.Info, false);
        RigApi.AssertError(await api.Post($"mount/{command}", BodyOf(command)), 501, "mount.notSupported");
        Assert.Empty(mount.Calls);
    }

    // One at a time

    [Theory]
    [InlineData("slew")]
    [InlineData("park")]
    [InlineData("unpark")]
    [InlineData("home")]
    public async Task During_a_movement_everything_else_is_refused(string running)
    {
        string id = await Under_way(running);
        foreach (string command in new[] { "slew", "park", "unpark", "home" }) RigApi.AssertError(await api.Post($"mount/{command}", BodyOf(command)), 409, "mount.busy");
        RigApi.AssertError(await api.Put("mount/tracking", new() { ["mode"] = "Stopped" }), 409, "mount.busy");
        RigApi.AssertError(await api.Post("mount/sync", new() { ["rightAscension"] = 1, ["declination"] = 1 }), 409, "mount.busy");
        Assert.Contains(api.ManualSlew.Move(hand, 1, SlewDirection.East, IsPins ? null : 1)?.Code, new[] { "mount.slewing", "mount.parked" });
        Assert.Single(mount.Calls);
        await Stop();
        Assert.Equal("canceled", (string?)(await Ended(id))["state"]);
    }

#if PINS
    private const bool IsPins = true;
#else
    private const bool IsPins = false;
#endif

    [Fact]
    public async Task During_a_press_nothing_else_is_begun()
    {
        Assert.Null(api.ManualSlew.Move(hand, 1, SlewDirection.East, IsPins ? null : 1));
        ContractCommands.AssertError(await api.Post("mount/slew", Target()), 409, "mount.busy");
        Assert.Equal(SlewPhase.Moving, api.ManualSlew.State.Phase);
        Assert.Empty(mount.Movements);
    }

    [Fact]
    public async Task Between_two_movements_of_a_centering_nobody_steers_by_hand()
    {
        Rig.Solver.Center = async (_, _, token) =>
        {
            await UntilCanceled(token);
            return new PlateSolveResult();
        };
        string id = await api.StartJob("mount/slew", Target(center: true));
        await RigApi.Until(() => mount.Movements.Length == 1 && !mount.Moving && mount.Target == null);
        Assert.Equal("mount.slewing", api.ManualSlew.Move(hand, 1, SlewDirection.East, IsPins ? null : 1)?.Code);
        await Stop();
        Assert.Equal("canceled", (string?)(await Ended(id))["state"]);
    }

    [Fact]
    public async Task A_centering_that_was_stopped_leaves_nothing_in_the_status_bar()
    {
        IProgress<ApplicationStatus>? progress = null;
        Rig.Solver.Center = async (_, given, token) =>
        {
            progress = given;
            given.Report(new ApplicationStatus { Status = "Slewing" });
            await UntilCanceled(token);
            return new PlateSolveResult();
        };
        string id = await api.StartJob("mount/slew", Target(center: true));
        await RigApi.Until(() => progress != null);
        await Stop();
        await Ended(id);
        // One that comes late
        progress!.Report(new ApplicationStatus { Status = "Slewing" });
        lock (Rig.StatusLines) Assert.Equal("", Rig.StatusLines.Last());
        lock (Rig.StatusLines) Assert.Contains("Slewing", Rig.StatusLines);
    }

    [Fact]
    public async Task The_same_request_moves_the_mount_once()
    {
        JsonObject body = Target();
        body["requestId"] = "same";
        (int status, JsonNode first) = await api.Post("mount/slew", body.DeepClone().AsObject());
        Assert.Equal(202, status);
        await Ended((string)first["jobId"]!);
        Assert.Equal(first.ToJsonString(), (await api.Post("mount/slew", body.DeepClone().AsObject())).Body.ToJsonString());
        Assert.Single(mount.Movements);
    }

    // Stop

    [Theory]
    [InlineData("slew")]
    [InlineData("park")]
    [InlineData("unpark")]
    [InlineData("home")]
    public async Task The_stop_ends_every_movement_and_answers_when_the_mount_stands(string command)
    {
        string id = await Under_way(command);
        (int status, JsonNode body) = await Stop();
        Assert.True(status == 200, body.ToJsonString());
        Assert.False(mount.Moving);
        Assert.Equal("canceled", (string?)(await api.Job(id))["state"]);
        Assert.Equal(1, mount.Movements.Count(call => call == "abort"));
    }

    [Theory]
    [InlineData("slew")]
    [InlineData("park")]
    [InlineData("home")]
    public async Task Canceling_the_job_stops_the_mount_and_not_only_the_waiting(string command)
    {
        // Like a park of ASCOM: NINA does not come back before the mount is there
        TaskCompletionSource end = FakeMount.Endless;
        mount.Travel = _ => end.Task;
        string id = await Under_way(command);
        await api.Send("DELETE", $"jobs/{id}");
        await PassUntil(() => Task.FromResult(mount.Movements.Contains("abort")));
        mount.Arrives = false;
        end.SetResult();
        Assert.Equal("canceled", (string?)(await Ended(id))["state"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_answer_of_the_stop_waits_until_the_driver_has_returned(bool afterRestart)
    {
        TaskCompletionSource end = FakeMount.Endless;
        mount.Travel = _ => end.Task;
        await Under_way("slew");
        if (afterRestart)
        {
            FakeRig rig = Rig;
            await api.DisposeAsync();
            api = await RigApi.StartAsync(rig, clock, jobsClock);
        }
        Task<(int Status, JsonNode Body)> stop = api.Post("mount/stop");
        await PassUntil(() => Task.FromResult(mount.Movements.Contains("abort") && api.ManualSlew.Stopped.IsCompleted));
        await Task.Delay(1500);
        // The next movement would still be refused
        Assert.False(stop.IsCompleted);
        mount.Arrives = false;
        end.SetResult();
        Assert.Equal(200, (await Pass(stop)).Status);
        Assert.False(StoppableWork.MountMove.IsRunning);
    }

    [Fact]
    public async Task The_stop_button_of_the_socket_ends_a_job_too()
    {
        string id = await Under_way("park");
        Assert.Null(api.ManualSlew.Stop(hand, null));
        Assert.Equal("canceled", (string?)(await Ended(id))["state"]);
        Assert.Equal(["park", "abort"], mount.Movements);
    }

    [Fact]
    public async Task A_slew_the_driver_begins_after_the_abort_is_stopped_as_well()
    {
        TaskCompletionSource sent = FakeMount.Endless;
        mount.Travel = async _ =>
        {
            // The command is still on its way
            mount.Moving = false;
            await sent.Task;
            mount.Moving = true;
        };
        string id = await api.StartJob("mount/slew", Target());
        await RigApi.Until(() => mount.Movements.Length == 1);
        Task<(int Status, JsonNode Body)> stop = api.Post("mount/stop");
        await PassUntil(() => Task.FromResult(mount.Movements.Contains("abort")));
        mount.Arrives = false;
        // As a goto that NINA no longer waits for: it goes on
        mount.Slewing = () => mount.Movements.Count(call => call == "abort") < 2 && sent.Task.IsCompleted;
        sent.SetResult();
        // As fast as the other clocks, by which the mount gets its time to brake
        await PassUntil(() => Task.FromResult(stop.IsCompleted), 0.02);
        Assert.Equal(200, (await stop).Status);
        Assert.Equal(["slew 83.8 -5.4 J2000", "abort", "abort"], mount.Movements);
        Assert.Equal("canceled", (string?)(await Ended(id))["state"]);
    }

    /// <summary>NINA's centering: a sync, which cannot be canceled, and the next slew.</summary>
    private async Task<PlateSolveResult> Correct(CancellationToken token)
    {
        await Rig.Solver.Telescope!.Sync(FakeRig.Position(1, 1));
        await Rig.Solver.Telescope.SlewToCoordinatesAsync(FakeRig.Position(2, 2), token);
        return new PlateSolveResult { Success = true };
    }

    [Fact]
    public async Task A_stop_during_the_sync_of_a_centering_is_not_followed_by_a_slew()
    {
        TaskCompletionSource synced = FakeMount.Endless;
        mount.Syncing = synced.Task;
        Rig.Solver.Center = (_, _, token) => Correct(token);
        string id = await api.StartJob("mount/slew", Target(center: true));
        await RigApi.Until(() => mount.Movements.Length == 2);
        Task<(int Status, JsonNode Body)> stop = api.Post("mount/stop");
        await PassUntil(() => Task.FromResult(mount.Movements.Contains("abort")));
        synced.SetResult();
        Assert.Equal(200, (await Pass(stop)).Status);
        Assert.Equal("canceled", (string?)(await Ended(id))["state"]);
        Assert.Equal(["slew 83.8 -5.4 J2000", "sync 15 1 J2000", "abort"], mount.Movements);
    }

    [Fact]
    public async Task A_stop_ends_a_centering_of_before_a_restart_of_the_server()
    {
        TaskCompletionSource solving = FakeMount.Endless;
        Rig.Solver.Center = async (_, _, token) =>
        {
            solving.SetResult();
            await UntilCanceled(token);
            return await Correct(token);
        };
        await api.StartJob("mount/slew", Target(center: true));
        await solving.Task;
        FakeRig rig = Rig;
        await api.DisposeAsync();
        api = await RigApi.StartAsync(rig, clock, jobsClock);
        mount.Calls.Clear();

        foreach (string command in new[] { "slew", "park", "unpark", "home" }) RigApi.AssertError(await api.Post($"mount/{command}", BodyOf(command)), 409, "mount.busy");
        RigApi.AssertError(await api.Put("mount/tracking", new() { ["mode"] = "Stopped" }), 409, "mount.busy");
        Assert.Equal("mount.slewing", api.ManualSlew.Move(hand, 1, SlewDirection.East, IsPins ? null : 1)?.Code);
        Assert.Equal(200, (await Stop()).Status);
        Assert.False(StoppableWork.Centering.IsRunning);
        // The old server sends its own as well
        Assert.All(mount.Movements, call => Assert.Equal("abort", call));
        mount.Calls.Clear();
        RigApi.AssertSucceeded(await api.RunJob("mount/slew", Target()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_slew_that_slips_through_after_the_stop_is_aborted_at_once(bool tellsTarget)
    {
        TaskCompletionSource end = FakeMount.Endless;
        mount.Travel = async _ =>
        {
            mount.Moving = false;
            mount.Target = null;
            await end.Task;
        };
        string id = await api.StartJob("mount/slew", Target());
        await RigApi.Until(() => mount.Movements.Length == 1);
        await api.Send("DELETE", $"jobs/{id}");
        if (tellsTarget) mount.Slewing = () => mount.Movements.Count(call => call == "abort") < 2;
        await PassUntil(() => Task.FromResult(mount.Movements.Contains("abort")));
        // Without a target the mount has to be seen standing before
        if (!tellsTarget) await Task.Delay(600);
        // The target tells it also if the mount was not seen standing; it still brakes then
        if (tellsTarget) mount.Target = FakeRig.Position(3, 3);
        mount.Moving = true;
        long began = Environment.TickCount64;
        await RigApi.Until(() => mount.Movements.Count(call => call == "abort") == 2);
        Assert.InRange(Environment.TickCount64 - began, 0, 2000);
        Assert.Equal("running", (string?)(await api.Job(id))["state"]);
        mount.Arrives = false;
        end.SetResult();
        Assert.Equal("canceled", (string?)(await Ended(id))["state"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_driver_that_hangs_is_only_believed_while_the_mount_stands(bool timesOut)
    {
        TaskCompletionSource never = FakeMount.Endless;
        mount.Travel = _ => never.Task;
        string id = await Under_way("slew");
        if (!timesOut) await api.Send("DELETE", $"jobs/{id}");
        else while (!mount.Movements.Contains("abort"))
        {
            jobsClock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(20);
        }
        await PassUntil(() => Task.FromResult(api.ManualSlew.Stopped.IsCompleted));
        Assert.Null(await api.ManualSlew.Stopped);
        mount.Slewing = () => true;
        await RigApi.Until(async () =>
        {
            jobsClock.Advance(TimeSpan.FromSeconds(5));
            return (string?)(await api.Job(id))["state"] != "running";
        });
        RigApi.AssertFailed(await api.Job(id), "mount.stopNotConfirmed");
        mount.Slewing = () => false;
        never.SetResult();
    }

    [Fact]
    public async Task A_stop_in_NINA_ends_a_centering_too()
    {
        Rig.Solver.Center = async (_, _, token) =>
        {
            // NINA's own stop button: NINA still says that the slew succeeded
            mount.Arrives = false;
            mount.Position = FakeRig.Position(5, 5);
            await Correct(token);
            return await Correct(token);
        };
        RigApi.AssertFailed(await api.RunJob("mount/slew", Target(center: true)), "mount.notReached");
        Assert.Equal(["slew 83.8 -5.4 J2000", "sync 15 1 J2000", "slew 30 2 J2000"], mount.Movements);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stop_while_the_guider_starts_again_stops_that_too(bool isStarting)
    {
        var guider = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Rig.Guider.Command = (method, args) =>
        {
            if (method.Name is not ("StopGuiding" or "StartGuiding")) return null;
            guider.Enqueue(method.Name);
            return method.Name == "StopGuiding" ? Task.FromResult(true) : Started((CancellationToken)args![2]!);
        };
        static async Task<bool> Started(CancellationToken token)
        {
            await UntilCanceled(token);
            return true;
        }
        Rig.Solver.Center = async (_, _, token) =>
        {
            if (!isStarting) await UntilCanceled(token);
            return new PlateSolveResult { Success = true };
        };
        string id = await api.StartJob("mount/slew", Target(center: true));
        await RigApi.Until(() => guider.Count == (isStarting ? 2 : 1) && mount.Movements.Length == 1);
        await Stop();
        Assert.Equal("canceled", (string?)(await Ended(id))["state"]);
        Assert.Equal(isStarting ? ["StopGuiding", "StartGuiding", "StopGuiding"] : ["StopGuiding"], guider);
    }

    [Fact]
    public async Task A_driver_that_does_not_answer_is_not_asked_again_and_again()
    {
        TaskCompletionSource end = FakeMount.Endless;
        mount.Travel = _ => end.Task;
        string id = await Under_way("slew");
        using var hangs = new ManualResetEventSlim();
        int asked = 0;
        mount.Slewing = () =>
        {
            Interlocked.Increment(ref asked);
            hangs.Wait();
            return false;
        };
        await api.Send("DELETE", $"jobs/{id}");
        await RigApi.Until(() => asked > 0);
        await Task.Delay(5000);
        // One of the job, and one of the stop
        Assert.InRange(asked, 1, 2);
        hangs.Set();
        mount.Arrives = false;
        end.SetResult();
        Assert.Equal("canceled", (string?)(await Ended(id))["state"]);
    }

    [Fact]
    public async Task When_the_shutdown_parks_a_canceled_job_leaves_the_mount_alone()
    {
        TaskCompletionSource end = FakeMount.Endless;
        mount.Travel = _ => end.Task;
        string id = await Under_way("park");
        await api.Send("DELETE", $"jobs/{id}");
        await PassUntil(() => Task.FromResult(mount.Movements.Contains("abort")));
        SecureObservatoryService shutdown = SecureObservatoryService.Instance;
        TimeSpan grace = shutdown.ActivityStopGrace;
        shutdown.ActivityStopGrace = TimeSpan.FromMilliseconds(600);
        using var mediators = new MediatorsScope(Rig.Mediators);
        try
        {
            shutdown.Start(new() { Park = true, CloseDome = false, CloseCover = false, WarmCamera = false, Disconnect = false });
            await RigApi.Until(() => mount.Movements.Count(call => call == "park") == 2);
            Assert.True(shutdown.IsParking);
            int aborts = mount.Movements.Count(call => call == "abort");
            await Task.Delay(1500);
            Assert.True(mount.Moving);
            Assert.Equal(aborts, mount.Movements.Count(call => call == "abort"));
        }
        finally
        {
            end.SetResult();
            await shutdown.Run;
            shutdown.ActivityStopGrace = grace;
        }
        Assert.False(shutdown.IsParking);
        await Ended(id);
    }

    [Fact]
    public async Task Another_mount_is_not_sent_to_the_target_of_the_first_one()
    {
        Rig.Solver.Center = (_, _, token) =>
        {
            Rig.Mount.Driver = InterfaceFake.Create<ITelescope>((_, _) => null);
            return Correct(token);
        };
        RigApi.AssertFailed(await api.RunJob("mount/slew", Target(center: true)), "mount.notConnected");
        Assert.Equal(["slew 83.8 -5.4 J2000"], mount.Movements);
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("set-park-position")]
    public async Task While_the_hand_controller_slews_the_mount_is_told_no_position(string command)
    {
        mount.Moving = true;
        RigApi.AssertError(await api.Post($"mount/{command}", command == "sync" ? new() { ["rightAscension"] = 1, ["declination"] = 1 } : null), 409, "mount.slewing");
        Assert.Empty(mount.Calls);
    }

    [Fact]
    public async Task What_NINA_parks_while_a_centering_ends_is_not_aborted_again()
    {
        TaskCompletionSource synced = FakeMount.Endless;
        mount.Syncing = synced.Task;
        Rig.Solver.Center = (_, _, token) => Correct(token);
        string id = await api.StartJob("mount/slew", Target(center: true));
        await RigApi.Until(() => mount.Movements.Length == 2);
        await api.Send("DELETE", $"jobs/{id}");
        await PassUntil(() => Task.FromResult(mount.Movements.Contains("abort")));
        // As before the roof closes; NINA has parked it meanwhile
        mount.Parked = Rig.Mount.Info.AtPark = true;
        synced.SetResult();
        Assert.Equal("canceled", (string?)(await Ended(id))["state"]);
        Assert.Equal(1, mount.Movements.Count(call => call == "abort"));
    }

    [Fact]
    public async Task A_mount_that_does_not_stop_is_reported()
    {
        string id = await Under_way("slew");
        mount.Slewing = () => true;
        ContractCommands.AssertError(await Stop(), 500, "mount.stopNotConfirmed");
        RigApi.AssertFailed(await Ended(id), "mount.stopNotConfirmed");
    }

    [Fact]
    public async Task A_stop_also_goes_out_when_nothing_seems_to_move()
    {
        Assert.Equal(200, (await Stop()).Status);
        Assert.Equal(["abort"], mount.Movements);
        Rig.Mount.Use(false);
        RigApi.AssertError(await Stop(), 409, "mount.notConnected");
    }

    [Fact]
    public async Task A_stop_does_not_wait_behind_a_driver_that_hangs()
    {
        TaskCompletionSource never = FakeMount.Endless;
        mount.Travel = _ => never.Task;
        await Under_way("slew");
        _ = api.Post("mount/stop");
        await PassUntil(() => Task.FromResult(mount.Movements.Contains("abort")));
        never.SetResult();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_shutdown_at_the_end_of_the_night_finds_it_and_ends_it(bool center)
    {
        string id;
        if (center)
        {
            Rig.Solver.Center = async (_, _, token) => { await UntilCanceled(token); return new PlateSolveResult(); };
            id = await api.StartJob("mount/slew", Target(center: true));
        }
        else id = await Under_way("park");
        string name = center ? ActivityNames.Centering : ActivityNames.MountMove;
        RigActivity? activity = null;
        using (new MediatorsScope(Rig.Mediators))
        {
            await RigApi.Until(() => (activity = new MediatorSecureObservatoryRig().RunningActivities().SingleOrDefault(a => a.Name == name)) != null);
        }
        await activity!.Stop();
        Assert.Equal("canceled", (string?)(await Ended(id))["state"]);
        Assert.Contains("abort", mount.Movements);
        Assert.False(activity.IsRunning());
    }

    // The true end

    [Fact]
    public async Task A_slew_the_mount_refuses_fails_with_the_reason_of_the_log()
    {
        mount.Answer = false;
        mount.Travel = _ =>
        {
            api.Log.Write("ERROR", "IndiTelescope.cs", "Slew rejected by mount - check mount limits");
            return Task.CompletedTask;
        };
        ContractFixtures.AssertMatches("errors/mount.slewFailed.json", (await api.RunJob("mount/slew", Target()))["error"]!.ToJsonString());
    }

    [Fact]
    public async Task A_mount_that_stopped_on_the_way_has_not_arrived()
    {
        mount.Arrives = false;
        RigApi.AssertFailed(await api.RunJob("mount/slew", Target()), "mount.notReached");
        mount.Position = FakeRig.Position(83.8 / 15, -5.0);
        RigApi.AssertSucceeded(await api.RunJob("mount/slew", Target()));
    }

    [Fact]
    public async Task An_error_and_a_lost_connection_end_the_job()
    {
        mount.Travel = _ => throw new InvalidOperationException("driver broken");
        RigApi.AssertFailed(await api.RunJob("mount/slew", Target()), "mount.slewFailed", "driver broken");
        mount.Moving = false;
        mount.Travel = _ =>
        {
            Rig.Mount.Use(false);
            throw new NullReferenceException();
        };
        RigApi.AssertFailed(await api.RunJob("mount/slew", Target()), "mount.notConnected");
    }

    [Fact]
    public async Task Parked_is_only_what_the_mount_says_itself()
    {
        RigApi.AssertSucceeded(await api.RunJob("mount/park"), """{"atPark":true}""");
        Rig.Mount.Info.AtPark = true;
        RigApi.AssertSucceeded(await api.RunJob("mount/park"), """{"atPark":true}""");
        Assert.Equal(["park"], mount.Movements);

        // ASCOM drivers of NINA keep their errors to themselves
        mount.Parked = Rig.Mount.Info.AtPark = false;
        mount.Arrives = false;
        RigApi.AssertFailed(await api.RunJob("mount/park"), "mount.notReached");
    }

    [Fact]
    public async Task A_mount_without_a_park_position_is_not_parked_but_stands()
    {
        Rig.Mount.Info.CanPark = false;
        // What NINA answers then, although it worked
        mount.Answer = false;
        mount.Travel = _ => { api.Log.Write("ERROR", "TelescopeVM.cs", "Mount failed to park"); return Task.CompletedTask; };
        RigApi.AssertSucceeded(await api.RunJob("mount/park"), """{"atPark":false}""");
    }

    [Fact]
    public async Task Home_is_only_what_the_mount_says_itself()
    {
        RigApi.AssertSucceeded(await api.RunJob("mount/home"));
        // NINA would never end it
        RigApi.AssertSucceeded(await api.RunJob("mount/home"));
        Assert.Equal(["home"], mount.Movements);
        mount.AtHome = mount.Arrives = false;
        RigApi.AssertFailed(await api.RunJob("mount/home"), "mount.notReached");
    }

    [Fact]
    public async Task Unparking_follows_the_rule_of_the_profile_for_the_roof()
    {
        mount.Parked = Rig.Mount.Info.AtPark = true;
        Rig.DomeSettings.RefuseUnparkWithoutShutterOpen = true;
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        ContractCommands.AssertError(await api.Post("mount/unpark"), 409, "mount.shutterNotOpen");
        // NINA refuses it without a dome as well
        Rig.Dome.Use(false);
        RigApi.AssertError(await api.Post("mount/unpark"), 409, "mount.shutterNotOpen");
        Assert.Empty(mount.Calls);
        Rig.Dome.Use(true);
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterOpen;
        RigApi.AssertSucceeded(await api.RunJob("mount/unpark"));
        Rig.Mount.Info.AtPark = false;
        RigApi.AssertSucceeded(await api.RunJob("mount/unpark"));
        Assert.Equal(["unpark"], mount.Movements);
    }

    private TaskCompletionSource<bool> RoofThatCloses()
    {
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // NINA still says that it is open
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterOpen;
        Rig.Dome.Command = (method, _) => method.Name == "CloseShutter" ? closed.Task : null;
        return closed;
    }

    [Fact]
    public async Task While_the_roof_closes_the_mount_is_only_parked()
    {
        TaskCompletionSource<bool> closed = RoofThatCloses();
        string close = await api.StartJob("dome/close");
        foreach (string command in new[] { "slew", "home" }) RigApi.AssertError(await api.Post($"mount/{command}", BodyOf(command)), 409, "mount.busy", "The roof is closing");
        RigApi.AssertSucceeded(await api.RunJob("mount/park"), """{"atPark":true}""");
        Rig.Mount.Info.AtPark = true;
        RigApi.AssertError(await api.Post("mount/unpark"), 409, "mount.shutterNotOpen", "The roof is closing");
        Assert.Equal(["park"], mount.Movements);
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        closed.SetResult(true);
        RigApi.AssertSucceeded(await api.Ended(close));
        RigApi.AssertSucceeded(await api.RunJob("mount/unpark"));
    }

    [Fact]
    public async Task A_roof_that_begins_to_close_waits_for_no_centering_and_gets_no_further_slew()
    {
        TaskCompletionSource<bool> closed = RoofThatCloses();
        TaskCompletionSource solved = FakeMount.Endless;
        Rig.Solver.Center = async (_, _, token) =>
        {
            await solved.Task;
            return await Correct(token);
        };
        string id = await api.StartJob("mount/slew", Target(center: true));
        await RigApi.Until(() => mount.Movements.Length == 1 && !mount.Moving);
        string close = await api.StartJob("dome/close");
        solved.SetResult();
        RigApi.AssertFailed(await Ended(id), "mount.busy", "The roof is closing");
        // Nothing that would end a parking before the roof closes
        Assert.Equal(["slew 83.8 -5.4 J2000", "sync 15 1 J2000"], mount.Movements);
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        closed.SetResult(true);
        RigApi.AssertSucceeded(await api.Ended(close));
    }

    // Centering

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Centering_keeps_the_camera_for_itself_until_its_end(bool succeeds)
    {
        TaskCompletionSource solved = FakeMount.Endless;
        Rig.Solver.Center = async (_, _, _) =>
        {
            await solved.Task;
            return new PlateSolveResult { Success = succeeds };
        };
        string id = await api.StartJob("mount/slew", Target(center: true));
        await RigApi.Until(() => Rig.Camera.CaptureBlock != null);
        solved.SetResult();
        Assert.Equal(succeeds ? "succeeded" : "failed", (string?)(await Ended(id))["state"]);
        Assert.Null(Rig.Camera.CaptureBlock);
    }

    [Theory]
    [InlineData("camera", "camera.notConnected")]
    [InlineData("rotator", "rotator.notConnected")]
    [InlineData("focal length", "images.noFocalLength")]
    [InlineData("exposure", "mount.busy")]
    public async Task Centering_needs_more_than_the_mount(string what, string code)
    {
        if (what == "camera") Rig.Camera.Info.Connected = false;
        if (what == "rotator") Rig.Rotator.Info.Connected = false;
        if (what == "focal length") Rig.TelescopeSettings.FocalLength = double.NaN;
        if (what == "exposure") Rig.Camera.Info.IsExposing = true;
        RigApi.AssertError(await api.Post("mount/slew", Target(center: true, angle: 45)), 409, code);
        // A slew alone does not care
        RigApi.AssertSucceeded(await api.RunJob("mount/slew", Target()));
    }

    private static void AssertProgressFixture(JsonNode job)
    {
        JsonNode expected = ContractFixtures.Read("topics/jobs.mount.slew.json")[0]!;
        foreach (string field in new[] { "id", "startedAt" }) job[field] = (string?)expected[field];
        ContractFixtures.AssertMatches("topics/jobs.mount.slew.json", new JsonArray(job).ToJsonString());
    }

    [Fact]
    public async Task Centering_shows_its_steps_in_any_language()
    {
        Loc.Instance.ReloadLocale("de-DE");
        try
        {
            TaskCompletionSource end = FakeMount.Endless;
            IProgress<ApplicationStatus>? progress = null;
            Rig.Solver.Center = async (parameter, given, _) =>
            {
                Assert.Equal(83.8, parameter.Coordinates.RADegrees, 3);
                progress = given;
                await end.Task;
                return new PlateSolveResult { Success = true };
            };
            string id = await api.StartJob("mount/slew", Target(center: true));
            await RigApi.Until(() => progress != null);
            foreach ((string label, string step) in new[] { ("LblCameraStateExposing", "solving"), ("LblPlateSolveNotInsideToleranceReslew", "centering"), ("LblPlateSolving", "solving") })
            {
                progress!.Report(new ApplicationStatus { Status = Loc.Instance[label] });
                await RigApi.Until(async () => (string?)(await api.Job(id))["progress"]!["step"] == step);
                if (step == "centering") AssertProgressFixture(await api.Job(id));
            }
            end.SetResult();
            RigApi.AssertSucceeded(await Ended(id));
        }
        finally
        {
            Loc.Instance.ReloadLocale("en-US");
        }
    }

    [Fact]
    public async Task A_target_that_cannot_be_solved_is_a_failure_of_its_own()
    {
        Rig.Solver.Center = (_, _, _) => Task.FromResult(new PlateSolveResult { Success = false });
        ContractFixtures.AssertMatches("errors/mount.solveFailed.json", (await api.RunJob("mount/slew", Target(center: true)))["error"]!.ToJsonString());
        mount.Answer = false;
        RigApi.AssertFailed(await api.RunJob("mount/slew", Target(center: true)), "mount.slewFailed");
    }

    [Fact]
    public async Task With_an_angle_the_rotator_turns_too()
    {
        var turns = new List<float>();
        Rig.Rotator.Command = (method, args) =>
        {
            if (method.Name == "GetTargetPosition") return args![0];
            if (method.Name != "MoveRelative") return null;
            turns.Add((float)args![0]!);
            return Task.FromResult(0f);
        };
        double angle = 30;
        Rig.Solver.Capture = _ =>
        {
            double seen = angle;
            angle = 45;
            return Task.FromResult(new PlateSolveResult { Success = true, PositionAngle = seen });
        };
        Rig.Solver.Center = (_, _, _) => Task.FromResult(new PlateSolveResult { Success = true });
        RigApi.AssertSucceeded(await api.RunJob("mount/slew", Target(center: true, angle: 45)));
        Assert.Equal([15f], turns);
    }

    // Settings

    [Fact]
    public async Task Tracking_has_the_names_of_the_topic()
    {
        foreach (string mode in new[] { "Sidereal", "Stopped" }) Assert.Equal(200, (await api.Put("mount/tracking", new() { ["mode"] = mode })).Status);
        RigApi.AssertError(await api.Put("mount/tracking", new() { ["mode"] = "Lunar" }), 501, "mount.notSupported");
        foreach (string mode in new[] { "Custom", "sidereal", "0", "" }) RigApi.AssertError(await api.Put("mount/tracking", new() { ["mode"] = mode }), 400, "request.invalid");
        // NINA has asked the driver too early
        mount.Answer = false;
        mount.TracksAfter = TimeSpan.FromSeconds(1);
        Assert.Equal(200, (await api.Put("mount/tracking", new() { ["mode"] = "Sidereal" })).Status);
        mount.TracksAfter = null;
        RigApi.AssertError(await api.Put("mount/tracking", new() { ["mode"] = "Stopped" }), 500, "mount.failed");
        Assert.Equal(["tracking Sidereal", "tracking Stopped", "tracking Sidereal", "tracking Stopped"], mount.Calls);
    }

    [Fact]
    public async Task Syncing_tells_the_mount_where_it_points_unless_the_profile_forbids_it()
    {
        JsonObject Place() => new() { ["rightAscension"] = 83.8, ["declination"] = -5.4 };
        Assert.Equal(200, (await api.Post("mount/sync", Place())).Status);
        Rig.TelescopeSettings.NoSync = true;
        ContractCommands.AssertError(await api.Post("mount/sync", Place()), 409, "mount.syncDisabled");
        Rig.TelescopeSettings.NoSync = false;
        mount.Answer = false;
        RigApi.AssertError(await api.Post("mount/sync", Place()), 500, "mount.failed");
        Assert.Equal(["sync 83.8 -5.4 J2000", "sync 83.8 -5.4 J2000"], mount.Calls);
    }
}
