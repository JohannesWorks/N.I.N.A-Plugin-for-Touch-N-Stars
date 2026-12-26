using System.Text.Json.Nodes;
using NINA.Equipment.Equipment.MyDome;
using NINA.Equipment.Equipment.MySwitch;
using NINA.Equipment.Interfaces;
using TouchNStars.Server.Services;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>Dome and switches: what has to work at any time, and what must never happen at the same time.</summary>
[Collection(HostCollection.Name)]
public sealed class DomeSwitchApiTests : IAsyncLifetime
{
    private RigApi api = null!;
    private FakeRig Rig => api.Rig;
    private readonly List<string> calls = new();

    /// <summary>Calls that go on until the test ends them; a canceled one answers "no", as NINA's do.</summary>
    private readonly Dictionary<string, TaskCompletionSource<bool>> running = new();

    public async Task InitializeAsync()
    {
        api = await RigApi.StartAsync();
        Rig.DomeIsFollowing = false;
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterOpen;
        Rig.Dome.Command = (method, args) =>
        {
            if (method.IsSpecialName) return null;
            lock (calls) calls.Add(method.Name == "SlewToAzimuth" ? FormattableString.Invariant($"{method.Name} {args![0]}") : method.Name);
            TaskCompletionSource<bool>? end;
            lock (running) running.TryGetValue(method.Name, out end);
            if (end != null) ((CancellationToken)args![^1]!).Register(() => end.TrySetResult(false));
            return Carry(method.Name, end?.Task ?? Task.FromResult(true));
        };
    }

    /// <summary>A shutter has got there when NINA says yes, unless the test says otherwise.</summary>
    private async Task<bool> Carry(string call, Task<bool> work)
    {
        bool done = await work;
        if (done && call == "OpenShutter") Rig.Dome.Info.ShutterStatus = ShutterState.ShutterOpen;
        if (done && call == "CloseShutter") Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        return done;
    }

    public async Task DisposeAsync() => await api.DisposeAsync();

    private TaskCompletionSource<bool> KeepRunning(string call)
    {
        lock (running) return running[call] = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private string[] Calls
    {
        get { lock (calls) return calls.ToArray(); }
    }

    private Task<(int Status, JsonNode Body)> Follow(bool enabled) => api.Put("dome/following", new() { ["enabled"] = enabled });

    private async Task<string?> StateOf(string id) => (string?)(await api.Job(id))["state"];

    private static void AssertFixture(string code, JsonNode job)
    {
        Assert.Equal("failed", (string?)job["state"]);
        ContractFixtures.AssertMatches($"errors/{code}.json", job["error"]!.ToJsonString());
    }

    private static void AssertFixture(string code, int status, (int Status, JsonNode Body) answer)
    {
        Assert.Equal(status, answer.Status);
        ContractFixtures.AssertMatches($"errors/{code}.json", answer.Body.ToJsonString());
    }

    [Theory]
    [InlineData("dome/open", "OpenShutter")]
    [InlineData("dome/close", "CloseShutter")]
    [InlineData("dome/park", "Park")]
    [InlineData("dome/home", "FindHome")]
    [InlineData("dome/sync", "SlewToAzimuth 90")]
    public async Task Every_command_reaches_the_dome(string path, string call)
    {
        Rig.DomeTarget = _ => FakeRig.Horizontal(90);
        RigApi.AssertSucceeded(await api.RunJob(path));
        Assert.Equal([call], calls);
    }

    [Fact]
    public async Task A_slew_ends_following_first()
    {
        Rig.DomeIsFollowing = true;
        RigApi.AssertSucceeded(await api.RunJob("dome/slew", new() { ["azimuth"] = 180.5 }), """{"azimuth":180.5}""");
        Assert.Equal(["DisableFollowing", "SlewToAzimuth 180.5"], calls);
    }

    [Fact]
    public async Task Synchronizing_uses_the_position_of_the_mount()
    {
        // From NINA, which knows the settings for the side of the pier; the dome is at 180.5 degrees
        double target = 90.25;
        Rig.DomeTarget = mount => ReferenceEquals(mount, Rig.Mount.Info) ? FakeRig.Horizontal(target) : null;
        RigApi.AssertSucceeded(await api.RunJob("dome/sync"));
        target = 180;
        RigApi.AssertSucceeded(await api.RunJob("dome/sync"));
        Assert.Equal(["SlewToAzimuth 90.25"], calls);
        Rig.DomeTarget = null;
        RigApi.AssertFailed(await api.RunJob("dome/sync"), "dome.notReached");
        Rig.Mount.Use(false);
        RigApi.AssertError(await api.Post("dome/sync"), 409, "mount.notConnected");
        RigApi.AssertError(await api.Put("dome/following", new() { ["enabled"] = true }), 409, "mount.notConnected");
    }

    [Theory]
    [InlineData("dome/open")]
    [InlineData("dome/close")]
    [InlineData("dome/slew")]
    [InlineData("dome/park")]
    [InlineData("dome/home")]
    [InlineData("dome/sync")]
    public async Task What_the_dome_cannot_do_is_not_supported(string path)
    {
        Rig.Dome.Info = new DomeInfo { Connected = true };
        RigApi.AssertError(await api.Post(path, path == "dome/slew" ? new() { ["azimuth"] = 5 } : null), 501, "dome.notSupported");
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Why_NINA_did_not_move_the_shutter()
    {
        KeepRunning("OpenShutter").SetResult(false);
        KeepRunning("CloseShutter").SetResult(false);
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterOpening;
        AssertFixture("dome.notReached", await api.RunJob("dome/open"));
        Rig.SafetyMonitor.Info.IsSafe = false;
        AssertFixture("dome.unsafe", await api.RunJob("dome/open"));
        // Unsafe weather is no reason to stay open
        RigApi.AssertFailed(await api.RunJob("dome/close"), "dome.notReached");
        Rig.SafetyMonitor.Use(false);
        Rig.DomeSettings.RefuseUnsafeShutterOpenSansSafetyDevice = true;
        AssertFixture("dome.safetyMonitorNotConnected", await api.RunJob("dome/open"));
        Rig.DomeSettings.RefuseUnsafeShutterOpenSansSafetyDevice = false;

        Rig.DomeSettings.RefuseUnsafeShutterMove = true;
        Rig.Mount.Info.AtPark = false;
        AssertFixture("dome.mountNotParked", await api.RunJob("dome/open"));
        AssertFixture("dome.mountNotParked", await api.RunJob("dome/close"));
        Rig.Mount.Use(false);
        AssertFixture("dome.mountNotConnected", await api.RunJob("dome/close"));
        Rig.DomeSettings.RefuseUnsafeShutterMove = false;
        Rig.DomeSettings.ParkMountBeforeShutterMove = true;
        AssertFixture("dome.mountNotConnected", await api.RunJob("dome/close"));

        Rig.Dome.Command = (method, _) =>
        {
            if (method.Name != "CloseShutter") return null;
            Rig.Dome.Use(false);
            return Task.FromResult(false);
        };
        RigApi.AssertFailed(await api.RunJob("dome/close"), "dome.notConnected", "The connection to the device was lost");
    }

    [Fact]
    public async Task Closing_ends_an_opening_and_nothing_ends_the_closing()
    {
        KeepRunning("OpenShutter");
        TaskCompletionSource<bool> closed = KeepRunning("CloseShutter");
        string open = await api.StartJob("dome/open");
        await RigApi.Until(() => calls.Count == 1);
        string close = await api.StartJob("dome/close");
        Assert.Equal("canceled", (string?)(await api.Ended(open))["state"]);
        await RigApi.Until(() => calls.Count == 2);

        // NINA polls the dome only now and then and still says it is open
        RigApi.AssertError(await api.Post("dome/open"), 409, "dome.busy");
        RigApi.AssertError(await api.Post("dome/close"), 409, "dome.busy");
        foreach (string path in new[] { "dome/park", "dome/home", "dome/sync", "dome/slew" })
        {
            AssertFixture("dome.shutterClosing", 409, await api.Post(path, new() { ["azimuth"] = 5 }));
        }
        Assert.Equal(["OpenShutter", "CloseShutter"], calls);
        closed.SetResult(true);
        RigApi.AssertSucceeded(await api.Ended(close));
        RigApi.AssertSucceeded(await api.RunJob("dome/park"));
    }

    /// <summary>NINA answers yes if nothing moves any more, wherever the shutter has stopped.</summary>
    [Theory]
    [InlineData("dome/close", "CloseShutter", nameof(ShutterState.ShutterClosing), nameof(ShutterState.ShutterClosed), nameof(ShutterState.ShutterError))]
    [InlineData("dome/open", "OpenShutter", nameof(ShutterState.ShutterOpening), nameof(ShutterState.ShutterOpen), nameof(ShutterState.ShutterClosed))]
    public async Task Only_the_dome_itself_says_that_the_shutter_is_there(string path, string call, string moving, string there, string elsewhere)
    {
        Rig.Dome.Command = (method, _) =>
        {
            lock (calls) calls.Add(method.Name);
            Rig.DomeDriver.Shutter = Rig.Dome.Info.ShutterStatus = Enum.Parse<ShutterState>(elsewhere);
            return Task.FromResult(true);
        };
        RigApi.AssertFailed(await api.RunJob(path), "dome.notReached", $"The shutter stopped at {elsewhere}");

        Rig.Dome.Command = (method, _) =>
        {
            lock (calls) calls.Add(method.Name);
            Rig.DomeDriver.Shutter = Rig.Dome.Info.ShutterStatus = Enum.Parse<ShutterState>(moving);
            return Task.FromResult(true);
        };
        string id = await api.StartJob(path);
        await RigApi.Until(() => Calls.Count(name => name == call) == 2);
        await Task.Delay(400);
        Assert.Equal("running", await StateOf(id));
        Rig.DomeDriver.Shutter = Enum.Parse<ShutterState>(there);
        RigApi.AssertSucceeded(await api.Ended(id));
    }

    /// <summary>
    /// The opening is ended before NINA has noticed that it had begun. It would believe that the shutter is still closed
    /// and answer yes to the closing without doing anything.
    /// </summary>
    [Fact]
    public async Task Closing_waits_until_NINA_knows_that_the_shutter_is_not_closed_any_more()
    {
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        KeepRunning("OpenShutter");
        TaskCompletionSource<bool> closing = KeepRunning("CloseShutter");
        await api.StartJob("dome/open");
        await RigApi.Until(() => Calls.Length == 1);
        Rig.DomeDriver.Shutter = ShutterState.ShutterError;
        string close = await api.StartJob("dome/close");
        await Task.Delay(600);
        Assert.Equal(["OpenShutter"], Calls);
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterError;
        await RigApi.Until(() => Calls.Length == 2);
        Rig.DomeDriver.Shutter = null;
        closing.SetResult(true);
        RigApi.AssertSucceeded(await api.Ended(close));
        Assert.Equal(["OpenShutter", "CloseShutter"], Calls);
    }

    [Theory]
    [InlineData("a job")]
    [InlineData("the dome")]
    public async Task Whoever_closes_the_shutter_nothing_is_ended_but_by_stop(string who)
    {
        Rig.DomeIsFollowing = true;
        KeepRunning("SlewToAzimuth");
        KeepRunning("CloseShutter");
        string slew = await api.StartJob("dome/slew", new() { ["azimuth"] = 5 });
        await RigApi.Until(() => Calls.Length == 2);
        string? close = null;
        if (who == "a job") close = await api.StartJob("dome/close");
        // NINA has not noticed yet
        else Rig.DomeDriver.Shutter = ShutterState.ShutterClosing;
        await RigApi.Until(() => Calls.Length == (close == null ? 2 : 3));
        string[] before = Calls;

        foreach (string id in new[] { slew, close }.OfType<string>()) AssertFixture("dome.shutterClosing", 409, await api.Send("DELETE", $"jobs/{id}"));
        foreach (string path in new[] { "dome/slew", "dome/park", "dome/home", "dome/sync" })
        {
            AssertFixture("dome.shutterClosing", 409, await api.Post(path, new() { ["azimuth"] = 9 }));
        }
        AssertFixture("dome.shutterClosing", 409, await Follow(false));
        AssertFixture("dome.shutterClosing", 409, await Follow(true));
        Assert.Equal(before, Calls);
        Assert.Equal("running", await StateOf(slew));
        Assert.Empty(Rig.DomeDriver.Calls);

        Assert.Equal(200, (await api.Post("dome/stop")).Status);
        Assert.Equal(["StopAll"], Rig.DomeDriver.Calls);
        foreach (string id in new[] { slew, close }.OfType<string>()) Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
    }

    /// <summary>NINA closes the shutter of an ASCOM dome once it is parked.</summary>
    [Fact]
    public async Task Parking_goes_neither_with_an_opening_nor_is_it_ended_but_a_closing_may_come()
    {
        TaskCompletionSource<bool> parked = KeepRunning("Park"), opened = KeepRunning("OpenShutter");
        string open = await api.StartJob("dome/open");
        RigApi.AssertError(await api.Post("dome/park"), 409, "dome.busy", "dome.open is running");
        opened.SetResult(true);
        RigApi.AssertSucceeded(await api.Ended(open));

        string park = await api.StartJob("dome/park");
        await RigApi.Until(() => Calls.Contains("Park"));
        foreach (string path in new[] { "dome/open", "dome/slew", "dome/home", "dome/park" })
        {
            RigApi.AssertError(await api.Post(path, new() { ["azimuth"] = 9 }), 409, "dome.busy", "dome.park is running");
        }
        RigApi.AssertError(await api.Send("DELETE", $"jobs/{park}"), 409, "dome.shutterClosing");
        RigApi.AssertError(await Follow(false), 409, "dome.shutterClosing");
        string close = await api.StartJob("dome/close");
        await Task.Delay(400);
        Assert.Equal(("running", "running"), (await StateOf(park), await StateOf(close)));
        Assert.DoesNotContain("CloseShutter", Calls);
        parked.SetResult(true);
        RigApi.AssertSucceeded(await api.Ended(park));
        RigApi.AssertSucceeded(await api.Ended(close));
        Assert.Equal("CloseShutter", Calls[^1]);

        // Without a shutter it is a motion like the others
        Rig.Dome.Info = new DomeInfo { Connected = true, CanPark = true, CanFindHome = true, ShutterStatus = ShutterState.ShutterNone };
        KeepRunning("Park");
        park = await api.StartJob("dome/park");
        RigApi.AssertSucceeded(await api.RunJob("dome/home"));
        Assert.Equal("canceled", await StateOf(park));
    }

    /// <summary>
    /// NINA first waits for its next look at the dome, whether canceled or not, and only then ends whatever moves.
    /// </summary>
    private TaskCompletionSource EndsMovesLate(string call, Func<Task<bool>> afterwards)
    {
        var look = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<System.Reflection.MethodInfo, object?[]?, object?> others = Rig.Dome.Command!;
        Rig.Dome.Command = (method, args) =>
        {
            if (method.Name == "CloseShutter") Rig.DomeDriver.Shutter = ShutterState.ShutterClosing;
            if (method.Name != call) return others(method, args);
            lock (calls) calls.Add(call);
            return Run();
        };
        return look;

        async Task<bool> Run()
        {
            await look.Task;
            if (Rig.DomeDriver.Shutter == ShutterState.ShutterClosing) Rig.DomeDriver.Shutter = ShutterState.ShutterError;
            return await afterwards();
        }
    }

    [Fact]
    public async Task Closing_replaces_a_home_and_begins_when_NINA_has_ended_whatever_moved()
    {
        TaskCompletionSource look = EndsMovesLate("FindHome", () => throw new OperationCanceledException());
        bool turning = true;
        Rig.DomeDriver.Moving = () => turning;
        Rig.DomeDriver.WhenStopped = () => turning = false;
        string home = await api.StartJob("dome/home");
        await RigApi.Until(() => Calls.Length == 1);
        string close = await api.StartJob("dome/close");
        await Task.Delay(400);
        Assert.Equal(["FindHome"], Calls);
        Assert.Equal("running", await StateOf(close));

        look.SetResult();
        Assert.Equal("canceled", (string?)(await api.Ended(home))["state"]);
        await RigApi.Until(() => Calls.Length == 2);
        Assert.Equal(["StopAll"], Rig.DomeDriver.Calls);
        Assert.Equal(ShutterState.ShutterClosing, Rig.DomeDriver.Shutter);
        Rig.DomeDriver.Shutter = ShutterState.ShutterClosed;
        RigApi.AssertSucceeded(await api.Ended(close));
        Assert.Equal(["FindHome", "CloseShutter"], Calls);
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("open")]
    [InlineData("failed")]
    [InlineData("stopped before")]
    public async Task Closing_beside_a_parking_is_sent_once_when_that_has_ended(string end)
    {
        TaskCompletionSource look = EndsMovesLate("Park", () =>
        {
            if (end == "closed") Rig.DomeDriver.Shutter = Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
            return end == "failed" ? throw new InvalidOperationException("driver gone") : Task.FromResult(end != "stopped before");
        });
        string park = await api.StartJob("dome/park");
        await RigApi.Until(() => Calls.Length == 1);
        if (end == "stopped before") Assert.Equal(200, (await api.Post("dome/stop")).Status);
        int before = Calls.Length;
        string close = await api.StartJob("dome/close");
        await Task.Delay(400);
        Assert.Equal(before, Calls.Length);

        look.SetResult();
        Assert.Equal(end switch { "failed" => "failed", "stopped before" => "canceled", _ => "succeeded" }, (string?)(await api.Ended(park))["state"]);
        if (end != "closed")
        {
            await RigApi.Until(() => Calls.Contains("CloseShutter"));
            Assert.Equal(ShutterState.ShutterClosing, Rig.DomeDriver.Shutter);
            Rig.DomeDriver.Shutter = ShutterState.ShutterClosed;
        }
        RigApi.AssertSucceeded(await api.Ended(close));
        Assert.Equal(end == "closed" ? 0 : 1, Calls.Count(call => call == "CloseShutter"));
    }

    [Fact]
    public async Task Closing_right_after_a_stop_follows_the_one_that_is_still_ending()
    {
        var end = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<System.Reflection.MethodInfo, object?[]?, object?>? usual = Rig.Dome.Command;
        // Does not listen while it is being canceled
        Rig.Dome.Command = (method, args) => method.Name == "CloseShutter" ? end.Task : usual!(method, args);
        string first = await api.StartJob("dome/close");
        await Task.Delay(300);
        RigApi.AssertError(await api.Post("dome/close"), 409, "dome.busy");
        Assert.Equal(200, (await api.Post("dome/stop")).Status);
        string second = await api.StartJob("dome/close");
        await Task.Delay(300);
        Assert.Equal("running", await StateOf(second));
        Rig.Dome.Command = usual;
        end.SetResult(false);
        Assert.Equal("canceled", (string?)(await api.Ended(first))["state"]);
        RigApi.AssertSucceeded(await api.Ended(second));
        Assert.Equal(1, Calls.Count(call => call == "CloseShutter"));
    }

    /// <summary>NINA would only wait for the end of the closing that was stopped, and send nothing.</summary>
    [Theory]
    [InlineData("CloseShutter", "dome/close", ShutterState.ShutterClosing)]
    [InlineData("OpenShutter", "dome/open", ShutterState.ShutterOpening)]
    public async Task The_shutter_is_not_moved_again_before_the_stop_has_had_its_effect(string call, string path, ShutterState moving)
    {
        KeepRunning(call);
        string first = await api.StartJob(path);
        await Task.Delay(300);
        Rig.Dome.Info.ShutterStatus = moving;
        Assert.Equal(200, (await api.Post("dome/stop")).Status);
        lock (running) running.Clear();
        string second = await api.StartJob(path);
        await Task.Delay(700);
        Assert.Equal("canceled", await StateOf(first));
        Assert.Equal("running", await StateOf(second));
        Assert.Equal(1, Calls.Count(name => name == call));
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterError;
        RigApi.AssertSucceeded(await api.Ended(second));
        Assert.Equal(2, Calls.Count(name => name == call));
    }

    /// <summary>An opening that waits for the end of a home has not touched the shutter yet.</summary>
    private async Task<(string Open, TaskCompletionSource<bool> Home)> OpenDuringHome(ShutterState before = ShutterState.ShutterError)
    {
        Rig.Dome.Info.ShutterStatus = before;
        TaskCompletionSource<bool> home = KeepRunning("FindHome");
        await api.StartJob("dome/home");
        await RigApi.Until(() => Calls.Length == 1);
        return (await api.StartJob("dome/open"), home);
    }

    [Theory]
    [InlineData(ShutterState.ShutterClosed, "dome.notReached")]
    [InlineData(ShutterState.ShutterClosing, "dome.shutterClosing")]
    public async Task A_waiting_opening_does_not_open_a_roof_that_somebody_closes_meanwhile(ShutterState meanwhile, string code)
    {
        (string open, TaskCompletionSource<bool> home) = await OpenDuringHome();
        Rig.Dome.Info.ShutterStatus = meanwhile;
        home.SetResult(true);
        RigApi.AssertFailed(await api.Ended(open), code);
        Assert.DoesNotContain("OpenShutter", Calls);
    }

    [Theory]
    [InlineData("close")]
    [InlineData("cancel")]
    public async Task A_waiting_opening_can_always_be_ended(string how)
    {
        (string open, TaskCompletionSource<bool> home) = await OpenDuringHome();
        // By somebody in NINA
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosing;
        string? close = how == "close" ? await api.StartJob("dome/close") : null;
        if (close == null) Assert.Equal(200, (await api.Send("DELETE", $"jobs/{open}")).Status);
        Assert.Equal("canceled", (string?)(await api.Ended(open))["state"]);
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        home.SetResult(true);
        if (close != null) RigApi.AssertSucceeded(await api.Ended(close));
        await Task.Delay(300);
        Assert.Equal(["FindHome"], Calls);
    }

    /// <summary>An ASCOM dome closes its shutter completely before it opens it from an error. Ending that leaves it half open.</summary>
    [Fact]
    public async Task Closing_also_ends_an_opening_that_closes_the_shutter_first()
    {
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterError;
        KeepRunning("OpenShutter");
        string open = await api.StartJob("dome/open");
        await RigApi.Until(() => Calls.Length == 1);
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosing;
        string close = await api.StartJob("dome/close");
        Assert.Equal("canceled", (string?)(await api.Ended(open))["state"]);
        await Task.Delay(500);
        // NINA would only wait for the end of the closing that was ended
        Assert.Equal(["OpenShutter"], Calls);
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterError;
        RigApi.AssertSucceeded(await api.Ended(close));
        Assert.Equal(["OpenShutter", "CloseShutter"], Calls);
    }

    [Fact]
    public async Task Closing_does_not_believe_that_the_shutter_is_closed_right_after_an_opening()
    {
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        KeepRunning("OpenShutter");
        await api.StartJob("dome/open");
        await RigApi.Until(() => Calls.Length == 1);
        string close = await api.StartJob("dome/close");
        await Task.Delay(1000);
        Assert.Equal("running", await StateOf(close));
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterOpening;
        RigApi.AssertSucceeded(await api.Ended(close));
        Assert.Equal(["OpenShutter", "CloseShutter"], Calls);
    }

    [Fact]
    public async Task Closing_waits_for_every_stop_that_is_still_on_its_way()
    {
        using var first = new ManualResetEventSlim();
        int stops = 0;
        Rig.DomeDriver.WhenStopped = () => { if (Interlocked.Increment(ref stops) == 1) first.Wait(TimeSpan.FromSeconds(20)); };
        Task<(int Status, JsonNode Body)> slow = api.Post("dome/stop");
        await RigApi.Until(() => Volatile.Read(ref stops) == 1);
        Assert.Equal(200, (await api.Post("dome/stop")).Status);
        string close = await api.StartJob("dome/close");
        await Task.Delay(700);
        Assert.DoesNotContain("CloseShutter", Calls);
        first.Set();
        Assert.Equal(200, (await slow).Status);
        RigApi.AssertSucceeded(await api.Ended(close));
        Assert.Contains("CloseShutter", Calls);
    }

    [Fact]
    public async Task Closing_waits_for_the_end_of_a_canceled_slew()
    {
        TaskCompletionSource look = EndsMovesLate("SlewToAzimuth", () => Task.FromResult(false));
        string slew = await api.StartJob("dome/slew", new() { ["azimuth"] = 5 });
        await RigApi.Until(() => Calls.Contains("SlewToAzimuth"));
        Assert.Equal(200, (await api.Send("DELETE", $"jobs/{slew}")).Status);
        string close = await api.StartJob("dome/close");
        await Task.Delay(400);
        Assert.DoesNotContain("CloseShutter", Calls);
        look.SetResult();
        await RigApi.Until(() => Calls.Contains("CloseShutter"));
        Assert.Equal(ShutterState.ShutterClosing, Rig.DomeDriver.Shutter);
        Rig.DomeDriver.Shutter = ShutterState.ShutterClosed;
        RigApi.AssertSucceeded(await api.Ended(close));
    }

    [Fact]
    public async Task Opening_a_closed_roof_follows_a_home()
    {
        (string open, TaskCompletionSource<bool> home) = await OpenDuringHome(ShutterState.ShutterClosed);
        home.SetResult(true);
        RigApi.AssertSucceeded(await api.Ended(open));
        Assert.Equal(["FindHome", "OpenShutter"], Calls);
    }

    [Fact]
    public async Task What_NINA_believes_does_not_prove_that_the_roof_is_closed()
    {
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        Rig.DomeDriver.WhenShutterIsRead = () => throw new InvalidOperationException("no answer");
        RigApi.AssertFailed(await api.RunJob("dome/close"), "dome.notReached", "The dome does not tell where the shutter is");
        Rig.DomeDriver.WhenShutterIsRead = null;
        RigApi.AssertSucceeded(await api.RunJob("dome/close"));
    }

    /// <summary>The driver gave up waiting, but the shutter goes on.</summary>
    [Fact]
    public async Task A_closing_the_driver_does_not_wait_for_is_followed_to_its_end()
    {
        Rig.Dome.Command = (method, _) =>
        {
            if (method.Name != "CloseShutter") return null;
            Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosing;
            return Task.FromCanceled<bool>(new CancellationToken(true));
        };
        string close = await api.StartJob("dome/close");
        await Task.Delay(600);
        Assert.Equal("running", await StateOf(close));
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        RigApi.AssertSucceeded(await api.Ended(close));
    }

    /// <summary>Nobody has canceled anything, and the roof stands open: that must not look like the wish of the user.</summary>
    [Fact]
    public async Task A_driver_that_gives_up_closing_is_a_failure()
    {
        Rig.Dome.Command = (method, _) => method.Name == "CloseShutter" ? Task.FromCanceled<bool>(new CancellationToken(true)) : null;
        RigApi.AssertFailed(await api.RunJob("dome/close"), "dome.notReached", "The shutter stopped at ShutterOpen");
    }

    [Fact]
    public async Task A_stop_also_ends_a_closing_that_still_waits()
    {
        TaskCompletionSource look = EndsMovesLate("Park", () => Task.FromResult(false));
        string park = await api.StartJob("dome/park");
        await RigApi.Until(() => Calls.Length == 1);
        string close = await api.StartJob("dome/close");
        Assert.Equal(200, (await api.Post("dome/stop")).Status);
        Assert.Equal("canceled", (string?)(await api.Ended(close))["state"]);
        look.SetResult();
        Assert.Equal("canceled", (string?)(await api.Ended(park))["state"]);
        await Task.Delay(400);
        Assert.DoesNotContain("CloseShutter", Calls);
    }

    [Theory]
    [InlineData("dome/open", false)]
    [InlineData("dome/close", false)]
    [InlineData("dome/slew", true)]
    public async Task A_stop_while_the_shutter_is_being_read_is_not_overtaken(string command, bool turns)
    {
        if (command == "dome/open") Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        int reads = 0;
        // The first ones are those of the command itself, before it answers
        Rig.DomeDriver.WhenShutterIsRead = () => { if (Volatile.Read(ref reads) > 0) { Interlocked.Increment(ref reads); Thread.Sleep(500); } };
        TaskCompletionSource<bool>? before = turns ? KeepRunning("FindHome") : null;
        if (turns)
        {
            await api.StartJob("dome/home");
            await RigApi.Until(() => Calls.Length == 1);
        }
        int sent = Calls.Length;
        Volatile.Write(ref reads, 1);
        string id = await api.StartJob(command, turns ? new() { ["azimuth"] = 10 } : new());
        await RigApi.Until(() => Volatile.Read(ref reads) > 2);
        Assert.Equal(200, (await api.Post("dome/stop")).Status);
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
        await Task.Delay(700);
        Assert.DoesNotContain(Calls.Skip(sent), call => call.StartsWith("OpenShutter") || call.StartsWith("CloseShutter") || call.StartsWith("SlewToAzimuth"));
    }

    [Fact]
    public async Task Closing_does_not_end_a_home_while_NINA_closes_the_roof_itself()
    {
        TaskCompletionSource<bool> end = KeepRunning("FindHome");
        string home = await api.StartJob("dome/home");
        await RigApi.Until(() => Calls.Length == 1);
        Rig.DomeDriver.Shutter = Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosing;
        string close = await api.StartJob("dome/close");
        await Task.Delay(400);
        Assert.Equal("running", await StateOf(home));
        Assert.Empty(Rig.DomeDriver.Calls);
        Rig.DomeDriver.Shutter = Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        end.SetResult(true);
        RigApi.AssertSucceeded(await api.Ended(home));
        RigApi.AssertSucceeded(await api.Ended(close));
        Assert.Equal(["FindHome"], Calls);
    }

    [Theory]
    [InlineData("home")]
    [InlineData("park")]
    public async Task Closing_also_waits_for_the_buttons_of_NINA(string which)
    {
        FakeCommand button = which == "home" ? Rig.Dome.Connection.FindHomeCommand : Rig.Dome.Connection.ParkCommand;
        button.IsRunning = true;
        string close = await api.StartJob("dome/close");
        await Task.Delay(400);
        Assert.Empty(Calls);
        button.IsRunning = false;
        RigApi.AssertSucceeded(await api.Ended(close));
        Assert.Equal(["CloseShutter"], Calls);
    }

    [Fact]
    public async Task A_canceled_synchronization_turns_nothing_any_more()
    {
        Rig.DomeTarget = _ => FakeRig.Horizontal(90);
        TaskCompletionSource<bool> slew = KeepRunning("SlewToAzimuth");
        string sync = await api.StartJob("dome/sync");
        await RigApi.Until(() => Calls.Length == 1);
        Assert.Equal(200, (await api.Send("DELETE", $"jobs/{sync}")).Status);
        Assert.Equal("canceled", (string?)(await api.Ended(sync))["state"]);
        Assert.True(slew.Task.IsCompleted);
    }

    /// <summary>The driver of INDI returns as soon as the dome has begun to turn, and does not listen to a cancellation.</summary>
    [Fact]
    public async Task The_home_position_is_reached_when_the_dome_stands_still()
    {
        bool turning = true;
        Rig.DomeDriver.Moving = () => turning;
        string home = await api.StartJob("dome/home");
        await RigApi.Until(() => Calls.Length == 1);
        await Task.Delay(400);
        Assert.Equal("running", await StateOf(home));
        turning = false;
        RigApi.AssertSucceeded(await api.Ended(home));

        turning = true;
        home = await api.StartJob("dome/home");
        await RigApi.Until(() => Calls.Length == 2);
        await api.Send("DELETE", $"jobs/{home}");
        Assert.Equal("canceled", (string?)(await api.Ended(home))["state"]);
        Assert.Equal(["StopAll"], Rig.DomeDriver.Calls);
    }

    [Fact]
    public async Task A_dome_that_is_disconnected_while_it_turns_says_so()
    {
        Rig.Dome.Command = (method, _) =>
        {
            if (method.Name != "SlewToAzimuth") return null;
            Rig.Dome.Use(false);
            throw new NullReferenceException();
        };
        RigApi.AssertFailed(await api.RunJob("dome/slew", new() { ["azimuth"] = 5 }), "dome.notConnected");
    }

    /// <summary>NINA waits for the settle time of the profile when the shutter is closed.</summary>
    [Fact]
    public async Task A_closed_dome_may_turn_although_the_closing_has_not_quite_ended()
    {
        TaskCompletionSource<bool> settled = KeepRunning("CloseShutter");
        string close = await api.StartJob("dome/close");
        await RigApi.Until(() => Calls.Contains("CloseShutter"));
        AssertFixture("dome.shutterClosing", 409, await api.Post("dome/slew", new() { ["azimuth"] = 5 }));
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        RigApi.AssertSucceeded(await api.RunJob("dome/slew", new() { ["azimuth"] = 5 }), """{"azimuth":5}""");
        // Otherwise closing once more would be answered with "is running", and the roof would open after it
        RigApi.AssertError(await api.Post("dome/open"), 409, "dome.busy", "dome.close is running");
        settled.SetResult(true);
        RigApi.AssertSucceeded(await api.Ended(close));
    }

    [Fact]
    public async Task A_closing_replaces_an_opening_that_waits_for_a_home()
    {
        TaskCompletionSource<bool> homed = KeepRunning("FindHome");
        await api.StartJob("dome/home");
        await RigApi.Until(() => Calls.Contains("FindHome"));
        string open = await api.StartJob("dome/open");
        string close = await api.StartJob("dome/close");
        homed.TrySetResult(true);
        RigApi.AssertSucceeded(await api.Ended(close));
        Assert.Equal("canceled", (string?)(await api.Ended(open))["state"]);
        Assert.DoesNotContain("OpenShutter", Calls);
    }

    [Fact]
    public async Task A_shutter_somebody_else_closes_is_left_alone()
    {
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosing;
        AssertFixture("dome.shutterClosing", 409, await api.Post("dome/open"));
        AssertFixture("dome.shutterClosing", 409, await api.Post("dome/park"));
        RigApi.AssertSucceeded(await api.RunJob("dome/close"));
        Assert.Equal(["CloseShutter"], calls);
    }

    [Fact]
    public async Task A_newer_motion_replaces_the_one_before_but_not_the_shutter()
    {
        KeepRunning("SlewToAzimuth");
        TaskCompletionSource<bool> opened = KeepRunning("OpenShutter");
        string open = await api.StartJob("dome/open");
        string slew = await api.StartJob("dome/slew", new() { ["azimuth"] = 5 });
        await RigApi.Until(() => Calls.Length == 2);
        // NINA would end the opening
        RigApi.AssertError(await api.Post("dome/home"), 409, "dome.busy", "dome.open is running");
        string sync = await api.StartJob("dome/sync");
        Assert.Equal("canceled", (string?)(await api.Ended(slew))["state"]);
        Assert.Equal("running", (string?)(await api.Job(open))["state"]);
        opened.SetResult(true);
        RigApi.AssertSucceeded(await api.Ended(open));

        TaskCompletionSource<bool> home = KeepRunning("FindHome");
        string homing = await api.StartJob("dome/home");
        Assert.NotEqual("running", (string?)(await api.Ended(sync))["state"]);
        await RigApi.Until(() => Calls.Contains("FindHome"));
        // Its beginning may still stop the shutter
        open = await api.StartJob("dome/open");
        await Task.Delay(300);
        Assert.Equal(1, Calls.Count(call => call == "OpenShutter"));
        RigApi.AssertError(await api.Post("dome/home"), 409, "dome.busy", "dome.open is running");
        home.SetResult(true);
        RigApi.AssertSucceeded(await api.Ended(homing));
        await RigApi.Until(() => Calls.Count(call => call == "OpenShutter") == 2);
        RigApi.AssertSucceeded(await api.Ended(open));
        KeepRunning("FindHome").SetResult(false);
        RigApi.AssertFailed(await api.RunJob("dome/home"), "dome.notReached");
    }

    [Fact]
    public async Task Following_needs_an_open_shutter_and_a_canceled_one_is_switched_off_again()
    {
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        AssertFixture("dome.shutterNotOpen", 409, await Follow(true));
        Assert.Equal(202, (await Follow(false)).Status);
        // A dome that only turns
        Rig.Dome.Info = new DomeInfo { Connected = true, CanSetAzimuth = true, ShutterStatus = ShutterState.ShutterNone };
        Assert.Equal(202, (await Follow(true)).Status);
        await RigApi.Until(() => calls.Count == 2);
        Assert.Equal(["DisableFollowing", "EnableFollowing"], calls);

        KeepRunning("EnableFollowing");
        string on = (string)(await Follow(true)).Body["jobId"]!;
        await RigApi.Until(() => calls.Count == 3);
        string off = (string)(await Follow(false)).Body["jobId"]!;
        Assert.Equal("canceled", (string?)(await api.Ended(on))["state"]);
        RigApi.AssertSucceeded(await api.Ended(off));
        Assert.Equal(["EnableFollowing", "DisableFollowing", "DisableFollowing"], Calls[2..]);

        KeepRunning("EnableFollowing");
        on = (string)(await Follow(true)).Body["jobId"]!;
        await RigApi.Until(() => Calls.Length == 6);
        await api.Send("DELETE", $"jobs/{on}");
        Assert.Equal("canceled", (string?)(await api.Ended(on))["state"]);
        Assert.Equal(["EnableFollowing", "DisableFollowing"], Calls[5..]);
    }

    [Fact]
    public async Task Stop_ends_everything_and_tells_the_dome_also_without_a_job()
    {
        KeepRunning("OpenShutter");
        KeepRunning("SlewToAzimuth");
        string open = await api.StartJob("dome/open");
        string slew = await api.StartJob("dome/slew", new() { ["azimuth"] = 5 });
        await RigApi.Until(() => calls.Count == 2);
        Assert.Equal(200, (await api.Post("dome/stop")).Status);
        Assert.Equal("canceled", (string?)(await api.Ended(open))["state"]);
        Assert.Equal("canceled", (string?)(await api.Ended(slew))["state"]);
        Assert.Equal(200, (await api.Post("dome/stop")).Status);
        Assert.Equal(["StopAll", "StopAll"], Rig.DomeDriver.Calls);
        Assert.Equal(2, Calls.Count(call => call == "DisableFollowing"));
    }

    /// <summary>NINA waits until its next look at the dome before it says that following has ended.</summary>
    [Fact]
    public async Task A_stop_does_not_wait_for_following_and_tells_when_the_driver_fails()
    {
        KeepRunning("DisableFollowing");
        Assert.Equal(200, (await api.Post("dome/stop").WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Rig.DomeDriver.WhenStopped = () => throw new InvalidOperationException("driver gone");
        RigApi.AssertError(await api.Post("dome/stop"), 500, "dome.failed", "driver gone");
        Assert.Equal(2, Calls.Count(call => call == "DisableFollowing"));
    }

    /// <summary>The first stop hangs in the driver; the second one has to be tried all the same.</summary>
    [Fact]
    public async Task A_stop_never_waits_behind_another_one()
    {
        using var end = new ManualResetEventSlim();
        FakeMotionDevice dome = Rig.DomeDriver;
        dome.WhenStopped = () =>
        {
            if (dome.Calls.Length == 1) end.Wait(TimeSpan.FromSeconds(60));
        };
        Task<(int Status, JsonNode Body)> first = api.Post("dome/stop");
        await RigApi.Until(() => dome.Calls.Length == 1);
        Assert.Equal(200, (await api.Post("dome/stop").WaitAsync(TimeSpan.FromSeconds(5))).Status);
        end.Set();
        Assert.Equal(200, (await first).Status);
    }

    // Switch

    private void UseSwitches(Func<object?[], Task> set) => Rig.Switch.Command = (method, args) =>
        method.Name == "SetSwitchValue" ? set(args!) : null;

    private Task<(int Status, JsonNode Body)> Set(int id, double value) => api.Put("switch/value", new() { ["id"] = id, ["value"] = value });

    [Fact]
    public async Task A_switch_is_set_by_its_id_whatever_its_position()
    {
        var asked = new List<(short, double)>();
        UseSwitches(args =>
        {
            lock (asked) asked.Add(((short)args[0]!, (double)args[1]!));
            return Task.CompletedTask;
        });
        Rig.Switch.Info.WritableSwitches = new(new List<IWritableSwitch> { new FakeSwitch(5, "Five", 0), new FakeSwitch(3, "Three", 0) { Maximum = 100 } });
        RigApi.AssertSucceeded(await api.RunJob("switch/value", new() { ["id"] = 3, ["value"] = 60.5 }, "PUT"));
        Assert.Equal([((short)1, 60.5)], asked);
        RigApi.AssertError(await Set(0, 1), 409, "switch.noSuchSwitch");
        RigApi.AssertError(await Set(5, 1.5), 409, "switch.outOfRange", "\"Five\" takes 0 to 1");
        RigApi.AssertError(await Set(5, -0.5), 409, "switch.outOfRange");
        Assert.Single(asked);
    }

    private static readonly SecureObservatoryOptions OnlyTheRoof = new() { Park = false, CloseCover = false, WarmCamera = false, Disconnect = false };

    private static SecureStepStatus Step(SecureObservatoryService shutdown, string id) => shutdown.GetStatus().Steps.Single(step => step.Id == id);

    [Fact]
    public async Task The_shutdown_ends_an_opening_that_waits_for_a_home()
    {
        using var mediators = new MediatorsScope(Rig.Mediators);
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        // Does not listen to being canceled
        var home = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<System.Reflection.MethodInfo, object?[]?, object?> before = Rig.Dome.Command!;
        Rig.Dome.Command = (method, args) =>
        {
            object? answer = before(method, args);
            return method.Name == "FindHome" ? home.Task : answer;
        };
        await api.StartJob("dome/home");
        await RigApi.Until(() => Calls.Contains("FindHome"));
        string opening = await api.StartJob("dome/open");

        var shutdown = new SecureObservatoryService(new MediatorSecureObservatoryRig());
        shutdown.Start(OnlyTheRoof);
        await shutdown.Run;

        Assert.Equal("Stopped: dome opening.", Step(shutdown, SecureObservatoryService.StopActivities).Message);
        Assert.Equal(SecureStepState.Done, Step(shutdown, SecureObservatoryService.CloseDome).State);
        Assert.Equal("canceled", (string?)(await api.Ended(opening))["state"]);
        home.SetResult(true);
        await Task.Delay(1000);
        Assert.DoesNotContain("OpenShutter", Calls);
        Assert.Equal(ShutterState.ShutterClosed, Rig.Dome.Info.ShutterStatus);
    }

    [Fact]
    public async Task The_shutdown_ends_an_opening_that_moves_the_shutter_and_closes_the_roof()
    {
        using var mediators = new MediatorsScope(Rig.Mediators);
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        KeepRunning("OpenShutter");
        string opening = await api.StartJob("dome/open");
        await RigApi.Until(() => Calls.Contains("OpenShutter"));
        // Half open
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterError;
        Rig.Mount.Info.Connected = true;
        Rig.Mount.Info.AtPark = true;

        var shutdown = new SecureObservatoryService(new MediatorSecureObservatoryRig());
        shutdown.Start(OnlyTheRoof);
        await shutdown.Run;

        Assert.Equal("canceled", (string?)(await api.Ended(opening))["state"]);
        Assert.Equal("Shutter closed.", Step(shutdown, SecureObservatoryService.CloseDome).Message);
        Assert.Equal(["OpenShutter", "CloseShutter"], Calls);
    }

    /// <summary>NINA asks the dome only now and then: it may still believe that the roof is closed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // another opening has taken the place of the first one, and was canceled before it was sent
    public async Task The_shutdown_waits_until_NINA_knows_that_the_roof_is_not_closed(bool again)
    {
        using var mediators = new MediatorsScope(Rig.Mediators);
        Rig.Mount.Info.Connected = true;
        Rig.Mount.Info.AtPark = true;
        Rig.DomeDriver.Shutter = Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        KeepRunning("OpenShutter");
        string opening = await api.StartJob("dome/open");
        await RigApi.Until(() => Calls.Contains("OpenShutter"));
        Rig.DomeDriver.Shutter = ShutterState.ShutterError;
        if (again)
        {
            await api.Send("DELETE", $"jobs/{opening}");
            await api.Ended(opening);
            string second = await api.StartJob("dome/open");
            await api.Send("DELETE", $"jobs/{second}");
            await api.Ended(second);
        }

        var shutdown = new SecureObservatoryService(new MediatorSecureObservatoryRig());
        shutdown.Start(OnlyTheRoof);
        await Task.Delay(1500);
        Assert.Equal(SecureStepState.Running, Step(shutdown, SecureObservatoryService.StopActivities).State);
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterError;
        await RigApi.Until(() => Calls.Contains("CloseShutter"));
        Rig.DomeDriver.Shutter = ShutterState.ShutterClosed;
        await shutdown.Run;
        Assert.Equal("Shutter closed.", Step(shutdown, SecureObservatoryService.CloseDome).Message);
    }

    [Fact]
    public async Task An_opening_that_has_waited_is_not_sent_once_the_shutdown_has_begun()
    {
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterClosed;
        TaskCompletionSource<bool> home = KeepRunning("FindHome");
        await api.StartJob("dome/home");
        await RigApi.Until(() => Calls.Contains("FindHome"));
        string opening = await api.StartJob("dome/open");
        // Still busy with another step
        var guiding = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        SecureObservatoryService shutdown = SecureObservatoryService.Instance;
        using var mediators = new MediatorsScope(MediatorsScope.Create(InterfaceFake.Create<NINA.Equipment.Interfaces.Mediator.IGuiderMediator>((method, _) => method.Name switch
        {
            "GetInfo" => new NINA.Equipment.Equipment.MyGuider.GuiderInfo { Connected = true },
            "StopGuiding" => guiding.Task,
            _ => null
        })));
        shutdown.Start(new() { Park = false, CloseDome = false, CloseCover = false, WarmCamera = false, Disconnect = false });
        try
        {
            home.SetResult(true);
            string? state = (string?)(await api.Ended(opening))["state"];
            Assert.Contains(state, new[] { "failed", "canceled" });
        }
        finally
        {
            guiding.SetResult(true);
            await shutdown.Run;
        }
        Assert.DoesNotContain("OpenShutter", Calls);
    }

    [Fact]
    public async Task While_the_shutdown_runs_nothing_opens_the_roof()
    {
        using var mediators = new MediatorsScope(Rig.Mediators);
        Rig.Dome.Info.ShutterStatus = ShutterState.ShutterOpen;
        Rig.Mount.Info.Connected = true;
        Rig.Mount.Info.AtPark = true;
        TaskCompletionSource<bool> closing = KeepRunning("CloseShutter");
        SecureObservatoryService shutdown = SecureObservatoryService.Instance;
        shutdown.Start(OnlyTheRoof);
        try
        {
            await RigApi.Until(() => Calls.Contains("CloseShutter"));
            RigApi.AssertError(await api.Post("dome/open"), 409, "dome.busy");
        }
        finally
        {
            closing.TrySetResult(true);
            await shutdown.Run;
        }
        Assert.DoesNotContain("OpenShutter", Calls);
        RigApi.AssertSucceeded(await api.RunJob("dome/open"));
    }

    [Fact]
    public async Task What_a_switch_does_not_take_matches_the_fixtures()
    {
        AssertFixture("switch.noSuchSwitch", 409, await Set(7, 1));
        // Read-only
        RigApi.AssertError(await Set(2, 1), 409, "switch.noSuchSwitch");
        AssertFixture("switch.outOfRange", 409, await Set(1, 256));
        Rig.Switch.Info = new SwitchInfo { Connected = true };
        RigApi.AssertError(await Set(1, 1), 409, "switch.noSuchSwitch");
    }

    [Fact]
    public async Task Switches_do_not_wait_for_each_other_and_a_newer_value_replaces_the_older_one()
    {
        UseSwitches(args => (short)args[0]! == 0 && (double)args[1]! == 1 ? Task.Delay(-1, (CancellationToken)args[3]!) : Task.CompletedTask);
        string slow = (string)(await Set(0, 1)).Body["jobId"]!;
        RigApi.AssertSucceeded(await api.Ended((string)(await Set(1, 60)).Body["jobId"]!));
        Assert.Equal("running", (string?)(await api.Job(slow))["state"]);
        RigApi.AssertSucceeded(await api.Ended((string)(await Set(0, 0)).Body["jobId"]!));
        Assert.Equal("canceled", (string?)(await api.Job(slow))["state"]);
    }

    [Fact]
    public async Task A_switch_that_does_not_take_the_value_in_time_is_an_error()
    {
        UseSwitches(_ => throw new TimeoutException("Not done in time"));
        RigApi.AssertFailed(await api.RunJob("switch/value", new() { ["id"] = 0, ["value"] = 1 }, "PUT"), "switch.timeout", "Not done in time");
    }
}
