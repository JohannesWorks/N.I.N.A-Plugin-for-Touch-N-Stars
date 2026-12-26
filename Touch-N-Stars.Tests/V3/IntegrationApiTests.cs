using System.Text.Json.Nodes;
using NINA.Plugin.Livestack;
using NINA.Plugin.Livestack.LivestackDockables;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using TouchNStars.Server.V3.Integrations;
using TouchNStars.Server.V3.Integrations.Livestack;
using TouchNStars.Server.V3.Integrations.Tppa;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>TPPA, Livestack and the topic <c>plugins</c> over HTTP.</summary>
[Collection(HostCollection.Name)]
public sealed class IntegrationApiTests : IAsyncLifetime
{
    private RigApi api = null!;
    private FakeTppa tppa = null!;
    private FakeLivestack livestack = null!;

    public async Task InitializeAsync()
    {
        api = await RigApi.StartAsync(installed: new FakeAssemblies { [FakeAssemblies.Tppa] = "2.2.7.0", [FakeAssemblies.Livestack] = "9.9.0.0" });
        api.Rig.Mount.Info.AtPark = api.Rig.Mount.Info.Slewing = false;
        tppa = new FakeTppa(api.Rig.Broker);
        livestack = new FakeLivestack(api.Rig.Broker);
        await Topic("livestack", topic => (string?)topic["state"] == "stopped");
        await Topic("tppa", topic => (string?)topic["state"] == "idle");
    }

    public async Task DisposeAsync()
    {
        await api.DisposeAsync();
        LivestackMediator.LiveStackDockable = null;
    }

    private async Task<JsonNode> Topic(string name, Func<JsonNode, bool> condition)
    {
        JsonNode? topic = null;
        await RigApi.Until(async () => (topic = (await api.State())["topics"]![name]) != null && condition(topic));
        return topic!;
    }

    private Task Matches(string name, string fixture)
    {
        JsonNode expected = ContractFixtures.Read($"topics/{fixture}.json");
        return Topic(name, topic => JsonNode.DeepEquals(expected, JsonNode.Parse(topic.ToJsonString().Replace(api.Session, "b1f0c2d4e6a8"))));
    }

    public static IEnumerable<object[]> Fixtures => ContractCommands.Of("tppa").Concat(ContractCommands.Of("livestack"));

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task The_commands_match_the_fixtures(string name)
    {
        if (name is "tppa.pause" or "tppa.resume") tppa.Run();
        if (name.StartsWith("livestack."))
        {
            foreach (string filter in (string[])["Red", "Green", "Blue"]) livestack.Stack(filter, 1);
            if (name.EndsWith("remove-combination"))
            {
                if (Rendering.Missing != null) return;
                await Combine();
            }
        }
        await ContractCommands.AssertAnswer(api, name, answer =>
        {
            if (name.EndsWith("remove-combination")) answer["jobId"] = ((string)answer["jobId"]!).Replace("-2", "-1");
        });
    }

    [Fact]
    public async Task The_plugins_and_what_they_lack_are_listed()
    {
        await Matches("plugins", "plugins.found");
        tppa.Leave();
        api.Installed.Remove(FakeAssemblies.Livestack);
        await Matches("plugins", "plugins.missing");
        await Matches("tppa", "tppa.notAvailable");
        await Matches("livestack", "livestack.notAvailable");
        RigApi.AssertError(await api.Post("livestack/start"), 501, "plugin.notInstalled");
        RigApi.AssertError(await api.Post("tppa/start", TppaStart()), 501, "plugin.incompatible");
        // Installed, but NINA has refused to load it
        api.Installed[FakeAssemblies.Livestack] = "1.1.5.1";
        LivestackMediator.LiveStackDockable = null;
        foreach (string command in (string[])["start", "stop", "reset"]) RigApi.AssertError(await api.Post($"livestack/{command}"), 501, "plugin.incompatible");
    }

    private static JsonObject TppaStart(string? change = null)
    {
        JsonObject body = JsonNode.Parse("""{"manualMode":false,"startFromCurrentPosition":true}""")!.AsObject();
        if (change != null) foreach ((string name, JsonNode? value) in JsonNode.Parse(change)!.AsObject()) body[name] = value?.DeepClone();
        return body;
    }

    [Theory]
    [InlineData("""{"manualMode":null}""")]
    [InlineData("""{"startFromCurrentPosition":null}""")]
    [InlineData("""{"requestId":null}""")]
    [InlineData("""{"exposureTime":0}""")]
    [InlineData("""{"exposureTime":3601}""")]
    [InlineData("""{"exposureTime":"NaN"}""")]
    [InlineData("""{"gain":-2}""")]
    [InlineData("""{"binning":0}""")]
    [InlineData("""{"filter":""}""")]
    public async Task Impossible_values_do_not_reach_TPPA(string change)
    {
        RigApi.AssertError(await api.Post("tppa/start", TppaStart(change)), 400, "request.invalid");
        Assert.Empty(tppa.Commands);
    }

    [Fact]
    public async Task Two_clients_and_a_repeated_request_start_one_alignment()
    {
        JsonObject Same() => TppaStart("""{"requestId":"same"}""");
        var answers = await Task.WhenAll(api.Post("tppa/start", Same()), api.Post("tppa/start", Same()));
        Assert.Equal((string?)answers[0].Body["jobId"], (string?)answers[1].Body["jobId"]);
        await Topic("tppa", topic => (string?)topic["state"] == "running");
        RigApi.AssertError(await api.Post("tppa/start", TppaStart()), 409, "tppa.busy");
        // Nothing else moves the mount or takes pictures meanwhile
        RigApi.AssertError(await api.Post("guider/start", new JsonObject { ["calibrate"] = false }), 409, "guider.busy");
        // The app was closed and opened again: the job and the topic are still there
        string id = (string)answers[0].Body["jobId"]!;
        Assert.Equal("running", (string?)(await api.Job(id))["state"]);
        (int status, _) = await api.Post("tppa/stop");
        Assert.Equal(200, status);
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
        Assert.Equal(["Start", "Stop"], tppa.Commands);
    }

    [Fact]
    public async Task A_press_on_the_mount_keeps_it_from_starting()
    {
        var mount = new FakeMount(api.Rig);
        var hand = new SlewClient(() => true, (_, _) => { });
#if PINS
        double? rate = null;
#else
        double? rate = 1;
#endif
        Assert.Null(api.ManualSlew.Move(hand, 1, SlewDirection.East, rate));
        RigApi.AssertError(await api.Post("tppa/start", TppaStart()), 409, "tppa.busy");
        Assert.Null(api.ManualSlew.Stop(hand, null));
        Assert.Contains("abort", mount.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_stop_of_the_mount_ends_it_unless_the_user_moves_the_mount(bool manualMode)
    {
        _ = new FakeMount(api.Rig);
        JsonObject start = TppaStart();
        start["manualMode"] = manualMode;
        string id = await api.StartJob("tppa/start", start);
        await RigApi.Until(() => tppa.Command.Running);
        Assert.Equal(200, (await api.Post("mount/stop")).Status);
        if (manualMode)
        {
            await Task.Delay(500);
            Assert.True(tppa.Command.Running);
            Assert.Equal("running", (string?)(await api.Job(id))["state"]);
            Assert.Equal(200, (await api.Post("tppa/stop")).Status);
        }
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
    }

    [Fact]
    public async Task While_it_runs_neither_the_mount_nor_the_sequence_starts()
    {
        _ = new FakeMount(api.Rig);
        api.AsksPlugin = true;
        using var mediators = new MediatorsScope(api.Rig.Mediators);
        // At the computer
        tppa.Run();
        RigApi.AssertError(await api.Post("mount/park"), 409, "mount.busy");
        RigApi.AssertError(await api.Post("mount/slew", new JsonObject { ["rightAscension"] = 1, ["declination"] = 1, ["center"] = false }), 409, "mount.busy");
        Assert.Equal(200, (await api.Post("mount/stop")).Status);
        await RigApi.Until(() => !tppa.Command.Running);
        RigApi.AssertSucceeded(await api.RunJob("mount/park"), """{"atPark":true}""");
    }

    private Task<JsonNode> Combine(string blue = "Blue") => api.RunJob("livestack/combine", new JsonObject { ["target"] = "M 31", ["red"] = "Red", ["green"] = "Green", ["blue"] = blue });

    [RenderingFact]
    public async Task The_stacks_match_the_fixtures_and_their_pictures_change_their_id()
    {
        Assert.Equal(200, (await api.Post("livestack/start")).Status);
        LiveStackTab red = livestack.Stack("Red", 4);
        await Topic("livestack", topic => topic["targets"]!.AsArray().Count == 1);
        livestack.Stack("Green", 3);
        await Topic("livestack", topic => topic["targets"]![0]!["stacks"]!.AsArray().Count == 2);
        livestack.Stack("Blue", 2);
        await Topic("livestack", topic => topic["targets"]![0]!["stacks"]!.AsArray().Count == 3);
        RigApi.AssertSucceeded(await Combine());
        await Matches("livestack", "livestack.running");

        string address = $"api/v3/livestack/images/{api.Session}-1";
        using HttpResponseMessage picture = await api.Http.GetAsync($"{address}?maxDimension=16");
        Assert.Equal((200, "image/jpeg"), ((int)picture.StatusCode, picture.Content.Headers.ContentType!.MediaType));
        Assert.Contains("immutable", picture.Headers.CacheControl!.ToString());
        RigApi.AssertError(await api.Send("GET", $"livestack/images/{api.Session}-1?quality=101"), 400, "request.invalid");

        red.StackCount++;
        red.Render();
        await Topic("livestack", topic => (string?)topic["targets"]![0]!["stacks"]![0]!["imageId"] == $"{api.Session}-5");
        ContractCommands.AssertError(await api.Send("GET", $"livestack/images/{api.Session}-1"), 404, "livestack.notFound");
    }

    [RenderingFact]
    public async Task A_color_combination_is_made_again_once_its_stacks_have_grown()
    {
        foreach (string filter in (string[])["Red", "Green", "Blue"]) livestack.Stack(filter, 1);
        await Combine();
        ColorCombinationTab color = livestack.Color!;
        var red = (LiveStackTab)livestack.Dockable.Tabs[0];
        Assert.False(color.AreAligned);
        Assert.Equal(1, color.Refreshes);
        // Not while the stacker is at it
        red.Locked = true;
        red.StackCount = 2;
        color.NeedsRefresh = true;
        await Task.Delay(1500);
        Assert.Equal(1, color.Refreshes);
        ColorCombinationTab.Fails = true;
        red.Locked = false;
        await Topic("livestack", topic => (int?)topic["targets"]![0]!["stacks"]![3]!["redCount"] == 2);
        // One that fails is not tried again until there is another frame
        await Task.Delay(1500);
        Assert.Equal(2, color.Refreshes);
        ColorCombinationTab.Fails = false;
        red.StackCount = 3;
        await RigApi.Until(() => color.Refreshes == 3);
    }

    [RenderingFact]
    public async Task A_frame_while_the_colors_are_combined_leaves_one_combination_that_has_it()
    {
        foreach (string filter in (string[])["Red", "Green", "Blue"]) livestack.Stack(filter, 1);
        LiveStackTab[] stacks = livestack.Dockable.Tabs.Cast<LiveStackTab>().ToArray();
        ColorCombinationTab.Meanwhile = () =>
        {
            stacks[0].StackCount = 2;
            // Livestack makes one itself, too
            livestack.Dockable.Tabs.Add(new ColorCombinationTab(null!, stacks[0], stacks[1], stacks[2]));
        };
        RigApi.AssertSucceeded(await Combine());
        Assert.Equal(2, livestack.Color!.StackCountRed);
    }

    [RenderingFact]
    public async Task Combining_needs_the_stacks_and_keeps_the_old_one_if_it_fails()
    {
        foreach (string filter in (string[])["Red", "Green"]) livestack.Stack(filter, 1);
        var body = new JsonObject { ["target"] = "M 31", ["red"] = "Red", ["green"] = "Green", ["blue"] = "Blue" };
        ContractCommands.AssertError(await api.Post("livestack/combine", body.DeepClone().AsObject()), 409, "livestack.noSuchStack");
        RigApi.AssertError(await api.Post("livestack/remove-combination", new JsonObject { ["target"] = "M 31" }), 409, "livestack.noSuchStack");
        body.Remove("blue");
        RigApi.AssertError(await api.Post("livestack/combine", body), 400, "request.invalid");

        livestack.Stack("Blue", 1);
        RigApi.AssertSucceeded(await Combine());
        ColorCombinationTab old = livestack.Color!;
        ColorCombinationTab.Fails = true;
        JsonNode failed = await Combine();
        RigApi.AssertFailed(failed, "livestack.combineFailed");
        ContractFixtures.AssertMatches("errors/livestack.combineFailed.json", failed["error"]!.ToJsonString());
        Assert.Same(old, livestack.Color);
        ColorCombinationTab.Fails = false;
        RigApi.AssertSucceeded(await Combine());
        Assert.NotSame(old, livestack.Color);
        RigApi.AssertSucceeded(await api.RunJob("livestack/remove-combination", new JsonObject { ["target"] = "M 31" }));
        Assert.Null(livestack.Color);
    }

    [RenderingFact]
    public async Task Colors_of_a_color_camera_are_not_aligned_again()
    {
        foreach (string filter in (string[])["R_OSC", "G_OSC", "B_OSC"]) livestack.Stack(filter, 1);
        await api.RunJob("livestack/combine", new JsonObject { ["target"] = "M 31", ["red"] = "R_OSC", ["green"] = "G_OSC", ["blue"] = "B_OSC" });
        Assert.True(livestack.Color!.AreAligned);
    }

    [Fact]
    public async Task A_reset_waits_for_the_stacker_and_tells_if_something_stays()
    {
        LiveStackTab red = livestack.Stack("Red", 1);
        livestack.Stack("Ha", 1, "M 42");
        red.Locked = true;
        string id = await api.StartJob("livestack/reset");
        RigApi.AssertError(await api.Post("livestack/reset"), 409, "livestack.busy");
        Assert.Equal("running", (string?)(await api.Job(id))["state"]);
        red.Locked = false;
        RigApi.AssertSucceeded(await api.Ended(id));
        await Topic("livestack", topic => topic["targets"]!.AsArray().Count == 0);

        livestack.Stack("Red", 1);
        livestack.Dockable.RemoveTabCommand.Ignores = true;
        RigApi.AssertFailed(await api.RunJob("livestack/reset"), "livestack.failed");
    }

    [Fact]
    public async Task Started_and_stopped_at_the_computer_the_topic_tells_it()
    {
        livestack.Dockable.StartLiveStackCommand.IsRunning = true;
        await Topic("livestack", topic => (string?)topic["state"] == "running");
        // Runs already
        Assert.Equal(200, (await api.Post("livestack/start")).Status);
        Assert.Equal(0, livestack.Starts);
        livestack.IsBusy = true;
        Assert.Equal(200, (await api.Post("livestack/stop")).Status);
        await Topic("livestack", topic => (string?)topic["state"] == "stopping");
        ContractCommands.AssertError(await api.Post("livestack/start"), 409, "livestack.busy");
        livestack.Dockable.StartLiveStackCommand.IsRunning = false;
        await Matches("livestack", "livestack.stopped");
        // Stopping what does not run is no error
        Assert.Equal(200, (await api.Post("livestack/stop")).Status);
    }
}

/// <summary>With a clock that is moved by hand.</summary>
[Collection(HostCollection.Name)]
public sealed class IntegrationTimeTests : IDisposable
{
    private readonly ManualTimeProvider time = new();
    private readonly LiveState state;

    public IntegrationTimeTests() => state = new LiveState(new Dictionary<string, bool>(), time, session: "b1f0c2d4e6a8");

    public void Dispose() => state.Dispose();

    private JsonNode? Topic(string name) => JsonNode.Parse(state.GetStateJson())!["topics"]![name];

    [Fact]
    public async Task A_message_Livestack_does_not_hear_is_an_error()
    {
        var rig = new FakeRig();
        var livestack = new FakeLivestack(rig.Broker) { IsDeaf = true };
        var plugin = new LivestackPlugin(rig.Broker, new FakeAssemblies { [FakeAssemblies.Livestack] = "1.1.5.1" }.Find);
        using var source = new LivestackSource(plugin, state, _ => { }, time);
        using var jobs = new Jobs(state, _ => { }, time);
        var commands = new LivestackCommands(rig.Mediators, plugin, source, jobs, new SemaphoreSlim(1, 1), time);
        CommandResult answer = await time.Drive(commands.StartAsync(), LivestackCommands.AnswerLimit + TimeSpan.FromSeconds(2));
        Assert.Equal(500, answer.Status);
        ContractFixtures.AssertMatches("errors/livestack.notResponding.json", ContractJson.Serialize(answer.Body));
        livestack.Dockable.StartLiveStackCommand.IsRunning = true;
        Assert.Equal(500, (await time.Drive(commands.StopAsync(), LivestackCommands.AnswerLimit + TimeSpan.FromSeconds(2))).Status);
        LivestackMediator.LiveStackDockable = null;
    }

    private sealed class Adapter(string name, Action check) : ForeignPlugin(name, name, new Version(1, 0), _ => new(typeof(Adapter).Assembly, new Version(1, 0)))
    {
        protected override void Check(System.Reflection.Assembly assembly) => check();
    }

    [Fact]
    public async Task One_that_hangs_or_throws_does_not_hide_the_others()
    {
        using var hangs = new ManualResetEventSlim();
        using var source = new PluginsSource(
        [
            new Adapter("good", () => { }),
            new Adapter("throws", () => throw new MissingMemberException("Window has no Start")),
            new Adapter("hangs", () => hangs.Wait(TimeSpan.FromSeconds(60)))
        ], state, _ => { }, time);
        source.Start();
        await time.Until(() => Topic("plugins") != null, TimeSpan.FromSeconds(20));
        Assert.Equal(["ready", "incompatible", "incompatible"], Topic("plugins")!.AsObject().Select(plugin => (string?)plugin.Value!["status"]));
        hangs.Set();
        await time.Until(() => (string?)Topic("plugins")!["hangs"]!["status"] == "ready", TimeSpan.FromSeconds(20));
    }

    [Theory]
    [InlineData("tppa")]
    [InlineData("livestack")]
    public async Task What_cannot_be_read_is_an_error_and_not_empty(string name)
    {
        var rig = new FakeRig();
        Func<string, ForeignAssembly?> find = _ => throw new InvalidOperationException("driver gone");
        using ITopicSource source = name == "tppa"
            ? new TppaSource(new TppaPlugin(rig.Broker, find!), rig.Broker, () => false, state, _ => { }, time)
            : new LivestackSource(new LivestackPlugin(rig.Broker, find!), state, _ => { }, time);
        source.Start();
        await time.Until(() => Topic(name) != null);
        ContractFixtures.AssertMatches($"topics/{name}.error.json", Topic(name)!.ToJsonString());
    }
}
