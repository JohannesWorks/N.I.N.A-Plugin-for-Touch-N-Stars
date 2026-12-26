using System.Collections;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EmbedIO;
using EmbedIO.WebApi;
using NINA.Astrometry;
using NINA.Astrometry.Interfaces;
using NINA.Core.Enum;
using NINA.Core.Utility;
using NINA.Profile.Interfaces;
using NINA.Sequencer;
using NINA.Sequencer.Conditions;
using NINA.Sequencer.Container;
using NINA.Sequencer.Interfaces.Mediator;
using NINA.Sequencer.Mediator;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.SequenceItem.Imaging;
using NINA.Sequencer.SequenceItem.Utility;
using NINA.Sequencer.Trigger;
using NINA.Sequencer.Utility.DateTimeProvider;
using NINA.ViewModel.Sequencer;
using TouchNStars.Server.Controllers;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using Xunit;
using Xunit.Abstractions;

namespace TouchNStars.Tests.V3;

/// <summary>NINA's sequencer with a sequence of its own classes.</summary>
internal sealed class FakeSequencer
{
    public class Navigation : InterfaceFake;

    /// <summary>NINA's class has the property, but not the interface.</summary>
    public class SimpleSequence : InterfaceFake
    {
        public bool IsRunning { get; set; }
    }

    public FakeSequencer(ISequenceRootContainer? root = null)
    {
        Root = root;
        var sequencer = InterfaceFake.Create<ISequencer>((m, _) => m.Name == "get_MainContainer" ? Broken ? throw new InvalidOperationException("driver gone") : Root : null);
        var sequence2 = InterfaceFake.Create<ISequence2VM>((m, _) => m.Name switch
        {
            "get_Sequencer" => sequencer,
            "get_IsRunning" => Running,
            _ => null
        });
        var simple = DispatchProxy.Create<NINA.ViewModel.Interfaces.ISimpleSequenceVM, SimpleSequence>();
        Simple = (SimpleSequence)(object)simple;
        var navigation = DispatchProxy.Create<ISequenceNavigationVM, Navigation>();
        ((Navigation)(object)navigation).Handler = (m, _) => m.Name switch
        {
            "get_Initialized" => Initialized,
            "get_Sequence2VM" => sequence2,
            "get_SimpleSequenceVM" => simple,
            _ => null
        };
        Register = () => Mediator.RegisterSequenceNavigation(navigation);
        Register();
    }

    public Action Register { get; }
    public SequenceMediator Mediator { get; set; } = new();
    public ISequenceRootContainer? Root { get; set; }
    public bool Running { get; set; }
    public SimpleSequence Simple { get; }
    public bool Initialized { get; set; } = true;
    public bool Broken { get; set; }

    /// <summary>What NINA shows after its start.</summary>
    public static SequenceRootContainer Empty()
    {
        var root = new SequenceRootContainer { Name = "Sequence" };
        root.Add(new StartAreaContainer());
        root.Add(new TargetAreaContainer());
        root.Add(new EndAreaContainer());
        return root;
    }
}

public class TargetContainer(string? targetName) : SequentialContainer, IDeepSkyObjectContainer
{
    public InputTarget? Target { get; set; } = targetName == null ? null
        : new InputTarget(Angle.Zero, Angle.Zero, null) { TargetName = targetName };
    public NighttimeData? NighttimeData => null;
}

public class PlainTrigger : SequenceTrigger
{
    public override object Clone() => new PlainTrigger();
    public override bool ShouldTrigger(ISequenceItem previousItem, ISequenceItem nextItem) => false;
    public override Task Execute(ISequenceContainer context, IProgress<NINA.Core.Model.ApplicationStatus> progress, CancellationToken token) => Task.CompletedTask;
}

/// <summary>A condition as a plugin may bring it along.</summary>
public class PluginCondition : SequenceCondition
{
    public TimeSpan RemainingTime { get; set; }
    public double CurrentAltitude { get; set; } = double.NaN;
    public double CurrentIllumination => throw new InvalidOperationException("not ready");
    public string? InterruptReason { get; set; }
    public object Progress { get; set; } = new List<string> { "too much" };
    public DateTime TargetTime { get; set; } = new(2026, 12, 26, 1, 0, 0, DateTimeKind.Utc);
    public override object Clone() => new PluginCondition();
    public override bool Check(ISequenceItem previousItem, ISequenceItem nextItem) => true;
}

[Collection(MediatorsCollection.Name)]
public sealed class SequenceTopicTests
{
    private const string Ha = "NGC 7000";
    private readonly ManualTimeProvider time = new();
    private readonly FakeSequencer sequencer = new(FakeSequencer.Empty());
    private readonly SequenceReader reader;

    private readonly ITestOutputHelper output;

    public SequenceTopicTests(ITestOutputHelper output)
    {
        this.output = output;
        reader = new SequenceReader(sequencer.Mediator, time);
    }

    private SequentialContainer Area(int index) => (SequentialContainer)sequencer.Root!.Items[index];

    private JsonObject Read()
    {
        time.Advance(PollingSource.Interval);
        return JsonNode.Parse(ContractJson.Serialize(reader.Read()))!.AsObject();
    }

    private static T With<T>(T entity, SequenceEntityStatus status, string? name = null) where T : ISequenceEntity
    {
        if (name != null) entity.Name = name;
        entity.Status = status;
        return entity;
    }

    /// <summary>Without telling the condition, which would start its watchdog and calculate for itself.</summary>
    private static void AddQuietly(SequenceContainer container, ISequenceCondition condition) => ((IList)container.Conditions).Add(condition);

    private static IProfileService Profile()
    {
        var astrometry = InterfaceFake.Create<IAstrometrySettings>((_, _) => null);
        var profile = InterfaceFake.Create<IProfile>((m, _) => m.Name == "get_AstrometrySettings" ? astrometry : null);
        return InterfaceFake.Create<IProfileService>((m, _) => m.Name == "get_ActiveProfile" ? profile : null);
    }

    /// <summary>A sequence at its second target, in the third of twenty exposures.</summary>
    private void Fill()
    {
        SequenceRootContainer root = (SequenceRootContainer)sequencer.Root!;
        root.Add(new PlainTrigger());
        Area(0).Status = SequenceEntityStatus.FINISHED;
        Area(0).Add(With(new Annotation(), SequenceEntityStatus.FINISHED));
        Area(0).Add(With(new Annotation(), SequenceEntityStatus.FAILED));
        Area(1).Status = SequenceEntityStatus.RUNNING;

        var first = With(new TargetContainer("M 31"), SequenceEntityStatus.FINISHED);
        AddQuietly(first, With(Until(new DateTime(2026, 12, 26, 4, 30, 0, DateTimeKind.Utc)), SequenceEntityStatus.FINISHED));
        first.Add(With(new Annotation(), SequenceEntityStatus.SKIPPED));
        Area(1).Add(first);

        var second = With(new TargetContainer($" {Ha} "), SequenceEntityStatus.RUNNING, "something else");
        second.Add(With(new PlainTrigger(), SequenceEntityStatus.DISABLED));
        var altitude = new AltitudeCondition(Profile()) { Name = "Loop Until Altitude" };
        altitude.Data.TargetAltitude = 30.04;
        altitude.Data.CurrentAltitude = 48.3456;
        altitude.Data.ExpectedDateTime = new DateTime(2026, 12, 26, 2, 12, 34, DateTimeKind.Utc).ToLocalTime();
        altitude.Data.ExpectedTime = "03:12";
        AddQuietly(second, altitude);
        var lights = With(new SequentialContainer(), SequenceEntityStatus.RUNNING, "Lights");
        AddQuietly(lights, new LoopCondition { Name = "Loop For Iterations", Iterations = 20, CompletedIterations = 3 });
        second.Add(lights);
        Area(1).Add(second);
        Area(2).Add(new Annotation());
        // Last and not through Add: there it would check the rig
        ((IList)lights.Items).Add(With(Exposure(), SequenceEntityStatus.RUNNING, "Take Exposure"));
        sequencer.Running = true;
    }

    private static TakeExposure Exposure()
    {
        var rig = new FakeRig();
        return new TakeExposure(rig.Profile, rig.Camera.Mediator, null, rig.Images.Mediator, null);
    }

    private TimeCondition Until(DateTime utc)
    {
        DateTime local = utc.ToLocalTime();
        var provider = InterfaceFake.Create<IDateTimeProvider>((m, _) => m.Name switch
        {
            "GetRolloverTime" => TimeOnly.FromDateTime(local.AddHours(1)),
            "GetDateTime" => local,
            _ => null
        });
        return new TimeCondition([provider], provider)
        {
            DateTime = InterfaceFake.Create<ICustomDateTime>((m, _) => m.Name switch
            {
                "get_Now" => time.GetUtcNow().LocalDateTime,
                "get_UtcNow" => time.GetUtcNow().UtcDateTime,
                _ => null
            })
        };
    }

    /// <summary>The ids of a session go on counting; in the fixtures a sequence begins with 1.</summary>
    private string Comparable(JsonObject topic)
    {
        int first = int.Parse(SequenceController.GetOrCreateId(sequencer.Root!, SequenceController.ObjectType.Item)[3..]);
        Assert.Matches("^[0-9a-f]{16}$", (string)topic["revision"]!);
        topic["revision"] = "9f2c41d07be35a86";
        return Regex.Replace(topic.ToJsonString(), @"id_(\d+)", id => $"id_{int.Parse(id.Groups[1].Value) - first + 1}");
    }

    [Fact]
    public void A_running_sequence_matches_the_fixture()
    {
        Fill();
        ContractFixtures.AssertMatches("topics/sequence.running.json", Comparable(Read()));
    }

    [Fact]
    public void An_empty_one_matches_the_fixture_and_any_content_makes_it_loaded()
    {
        ContractFixtures.AssertMatches("topics/sequence.empty.json", Comparable(Read()));

        var root = (SequenceRootContainer)sequencer.Root!;
        root.Add(new PlainTrigger());
        Assert.True((bool)Read()["loaded"]!);
        root.Remove(root.Triggers[0]);
        Assert.False((bool)Read()["loaded"]!);
        Area(2).Add(new Annotation());
        Assert.True((bool)Read()["loaded"]!);
    }

    [Fact]
    public void Before_NINA_has_one_there_is_none_and_that_is_no_error()
    {
        sequencer.Initialized = false;
        ContractFixtures.AssertMatches("topics/sequence.none.json", Read().ToJsonString());
        sequencer.Initialized = true;
        sequencer.Root = null;
        ContractFixtures.AssertMatches("topics/sequence.none.json", Read().ToJsonString());

        // NINA's mediator throws as long as nothing is registered with it
        Assert.ThrowsAny<Exception>(() => new SequenceMediator().Initialized);
        ContractFixtures.AssertMatches("topics/sequence.none.json", ContractJson.Serialize(new SequenceReader(new SequenceMediator()).Read()));
        ContractFixtures.AssertMatches("topics/sequence.none.json", ContractJson.Serialize(new SequenceReader(null).Read()));
    }

    [Fact]
    public void Nothing_changes_just_because_time_passes()
    {
        Fill();
        AddQuietly(Area(0), new PluginCondition { RemainingTime = TimeSpan.FromMinutes(5) });
        string before = Read().ToJsonString();
        for (int i = 0; i < 20; i++) Assert.Equal(before, Read().ToJsonString());
    }

    [Fact]
    public void A_countdown_is_told_by_its_end_as_soon_as_it_moves()
    {
        var condition = new PluginCondition { RemainingTime = TimeSpan.FromMinutes(5) };
        AddQuietly(Area(0), condition);
        JsonObject Values() => Read()["values"]!.AsObject().Single().Value!.AsObject();
        Assert.Equal("00:05:00", (string)Values()["RemainingTime"]!);
        Assert.Equal("00:05:00", (string)Values()["RemainingTime"]!);

        // It starts now
        DateTime end = time.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(5);
        void Tick(double jitter = 0) => condition.RemainingTime = end - time.GetUtcNow().UtcDateTime - PollingSource.Interval + TimeSpan.FromMilliseconds(jitter);
        Tick();
        JsonObject counting = Values();
        Assert.Null(counting["RemainingTime"]);
        string until = (string)counting["remainingUntil"]!;
        Assert.InRange(DateTime.Parse(until).ToUniversalTime() - end, TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(1));
        for (int i = 0; i < 20; i++)
        {
            // Never calculated to the same moment twice
            Tick(i % 2 == 0 ? 700 : -700);
            Assert.Equal(until, (string)Values()["remainingUntil"]!);
        }

        // Paused, reset, given another time
        TimeSpan paused = condition.RemainingTime;
        for (int i = 0; i < 5; i++) Read();
        Assert.Equal(paused.ToString(@"hh\:mm\:ss"), (string)Values()["RemainingTime"]!);
        condition.RemainingTime = TimeSpan.FromMinutes(10);
        Assert.Equal("00:10:00", (string)Values()["RemainingTime"]!);
        condition.RemainingTime = TimeSpan.Zero;
        Assert.Equal("00:00:00", (string)Values()["RemainingTime"]!);
    }

    [Fact]
    public void What_a_plugin_brings_along_cannot_break_it()
    {
        AddQuietly(Area(0), new PluginCondition { InterruptReason = new string('x', 5000) });
        JsonObject values = Read()["values"]!.AsObject().Single().Value!.AsObject();
        // Neither what throws, nor NaN, nor a list
        Assert.Equal(["InterruptReason", "RemainingTime", "TargetTime"], values.Select(v => v.Key).Order());
        Assert.Equal(200, ((string)values["InterruptReason"]!).Length);
        Assert.Equal("2026-12-26T01:00:00Z", (string)values["TargetTime"]!);
    }

    /// <summary>NINA calculates the target altitude again and again, and shows that by an hourglass.</summary>
    [Fact]
    public void The_hourglass_of_NINA_is_no_change()
    {
        var altitude = new AltitudeCondition(Profile());
        AddQuietly(Area(0), altitude);
        altitude.Data.TargetAltitude = 30.001;
        altitude.Data.ExpectedTime = "03:12";
        string before = Read().ToJsonString();
        altitude.Data.TargetAltitude = 30.002;
        Assert.Equal("03:12\u231B", altitude.Data.ExpectedTime);
        Assert.Equal(before, Read().ToJsonString());
        Assert.Contains("\"ExpectedTime\":\"03:12\"", before);

        altitude.Data.ExpectedTime = "\u231B";
        Assert.Null(Read()["values"]!.AsObject().Single().Value!["ExpectedTime"]);
    }

    [Theory]
    [InlineData("1.01:30:05", "25:30:05")]
    [InlineData("10.00:00:00", "240:00:00")]
    [InlineData("23:59:59.9", "23:59:59")]
    [InlineData("-00:05:00", "-00:05:00")]
    [InlineData("-1.01:00:00", "-25:00:00")]
    public void A_time_left_is_told_in_hours_also_after_a_day(string span, string text)
    {
        AddQuietly(Area(0), new PluginCondition { RemainingTime = TimeSpan.Parse(span, System.Globalization.CultureInfo.InvariantCulture) });
        Assert.Equal(text, (string)Read()["values"]!.AsObject().Single().Value!["RemainingTime"]!);
    }

    [Fact]
    public void Numbers_are_rounded_whatever_their_type()
    {
        var condition = new PluginCondition { CurrentAltitude = 12.3456, Progress = 0.123456789f };
        AddQuietly(Area(0), condition);
        JsonNode values = Read()["values"]!.AsObject().Single().Value!;
        Assert.Equal("12.3", values["CurrentAltitude"]!.ToJsonString());
        Assert.Equal("0.1235", values["Progress"]!.ToJsonString());
        condition.Progress = float.NaN;
        Assert.Null(Read()["values"]!.AsObject().Single().Value!["Progress"]);
    }

    /// <summary>The whole topic goes out with every change, so this is what a restless plugin can cost at most.</summary>
    [Fact]
    public void A_value_that_never_stands_still_is_sent_once_per_second()
    {
        var condition = new PluginCondition();
        AddQuietly(Area(0), condition);
        var clock = new ManualTimeProvider();
        using var state = new LiveState(new Dictionary<string, bool>(), clock);
        using var source = new PollingSource("sequence", () =>
        {
            condition.Progress = (double)condition.GetHashCode() + clock.GetTimestamp();
            return Task.FromResult<object>(reader.Read());
        }, state, output.WriteLine, clock);
        source.Start();
        clock.Run();
        using EventSubscription events = state.Subscribe();
        for (int i = 0; i < 100; i++) clock.Advance(TimeSpan.FromMilliseconds(100));
        int changes = 0;
        while (events.Messages.TryRead(out string? json)) if (json.Contains("changed")) changes++;
        Assert.InRange(changes, 9, 11);
    }

    [Fact]
    public void An_item_has_one_status_in_the_whole_topic()
    {
        int reads = 0;
        // Finished right after it was asked for the first time
        var item = InterfaceFake.Create<ISequenceItem>((m, _) => m.Name switch
        {
            "get_Status" => reads++ == 0 ? SequenceEntityStatus.RUNNING : SequenceEntityStatus.FINISHED,
            "get_Name" => "Fast",
            _ => null
        });
        ((IList)Area(0).Items).Add(item);
        JsonObject topic = Read();
        Assert.Equal("Fast", (string)Assert.Single(topic["runningItems"]!.AsArray())!["name"]!);
        Assert.Equal("RUNNING", (string)topic["status"]!.AsObject().Single().Value!);
    }

    [Fact]
    public void An_expected_time_that_is_reached_or_unknown_is_left_out()
    {
        var altitude = new AltitudeCondition(Profile());
        AddQuietly(Area(0), altitude);
        JsonObject Values() => Read()["values"]!.AsObject().Single().Value!.AsObject();
        altitude.Data.ExpectedDateTime = DateTime.MinValue;
        Assert.Null(Values()["expectedAt"]);
        altitude.Data.ExpectedDateTime = time.GetUtcNow().LocalDateTime;
        Assert.Null(Values()["expectedAt"]);
        altitude.Data.ExpectedDateTime = time.GetUtcNow().LocalDateTime.AddHours(1);
        Assert.NotNull(Values()["expectedAt"]);
    }

    [Fact]
    public void What_runs_is_the_innermost_with_everything_that_runs_side_by_side()
    {
        var parallel = With(new ParallelContainer(), SequenceEntityStatus.RUNNING, "Both");
        var trigger = With(new PlainTrigger(), SequenceEntityStatus.RUNNING, "Flip");
        parallel.Add(trigger);
        ISequenceItem one = With(new Annotation(), SequenceEntityStatus.RUNNING, "One"), two = With(new Annotation(), SequenceEntityStatus.RUNNING, "Two");
        parallel.Add(one);
        parallel.Add(two);
        Area(1).Add(parallel);
        Area(1).Status = SequenceEntityStatus.RUNNING;
        string[] Running() => Read()["runningItems"]!.AsArray().Select(i => (string)i!["name"]!).ToArray();
        Assert.Equal(["Flip", "One", "Two"], Running());
        trigger.Status = one.Status = SequenceEntityStatus.FINISHED;
        Assert.Equal(["Two"], Running());
        // Between two items
        two.Status = SequenceEntityStatus.FINISHED;
        Assert.Equal(["Both"], Running());
    }

    [Fact]
    public void Targets_are_counted_wherever_they_are_but_not_within_each_other()
    {
        var group = new SequentialContainer();
        group.Add(new TargetContainer("M 1"));
        var outer = With(new TargetContainer(null), SequenceEntityStatus.RUNNING, "By its name");
        outer.Add(With(new TargetContainer("M 2"), SequenceEntityStatus.RUNNING));
        group.Add(outer);
        Area(1).Add(group);
        Area(1).Add(With(new TargetContainer("M 3"), SequenceEntityStatus.RUNNING));
        JsonObject topic = Read();
        Assert.Equal(3, (int)topic["targetCount"]!);
        Assert.Equal(2, (int)topic["target"]!["number"]!);
        Assert.Equal("By its name", (string)topic["target"]!["name"]!);

        outer.Status = SequenceEntityStatus.FINISHED;
        Assert.Equal("M 3", (string)Read()["target"]!["name"]!);
    }

    [Fact]
    public void Conditions_count_only_where_something_runs()
    {
        var idle = new SequentialContainer();
        AddQuietly(idle, new LoopCondition { Name = "idle" });
        var busy = With(new SequentialContainer(), SequenceEntityStatus.RUNNING);
        AddQuietly(busy, With(new LoopCondition(), SequenceEntityStatus.DISABLED, "off"));
        AddQuietly(busy, With(new LoopCondition(), SequenceEntityStatus.FINISHED, "done"));
        Area(1).Add(idle);
        Area(1).Add(busy);
        Assert.Equal(["done"], Read()["activeConditions"]!.AsArray().Select(c => (string)c!["name"]!));
    }

    [Fact]
    public void The_revision_follows_the_structure_only()
    {
        Fill();
        string Revision() => (string)Read()["revision"]!;
        string before = Revision();
        ISequenceItem item = Area(0).Items[0];
        item.Status = SequenceEntityStatus.RUNNING;
        item.Name = "renamed";
        Assert.Equal(before, Revision());
        Area(0).MoveDown(item);
        string moved = Revision();
        Assert.NotEqual(before, moved);
        Area(0).Remove(item);
        Assert.NotEqual(moved, Revision());

        string filled = Revision();
        sequencer.Root = FakeSequencer.Empty();
        Assert.NotEqual(filled, Revision());
    }

    [Fact]
    public void An_item_on_its_way_to_another_place_keeps_its_id()
    {
        ISequenceItem item = With(new Annotation(), SequenceEntityStatus.FINISHED), other = With(new Annotation(), SequenceEntityStatus.FAILED);
        Area(0).Add(item);
        Area(0).Add(other);
        string Id(string status) => Read()["status"]!.AsObject().Single(s => (string)s.Value! == status).Key;
        string id = Id("FINISHED"), otherId = Id("FAILED");

        Area(0).Remove(item);
        Read(); // it is nowhere
        Area(2).Add(item);
        Assert.Equal(id, Id("FINISHED"));

        // Gone for good, and forgotten
        Area(0).Remove(other);
        Read();
        Read();
        Area(0).Add(other);
        Assert.NotEqual(otherId, Id("FAILED"));
    }

    [Fact]
    public async Task It_can_be_read_while_NINA_changes_it()
    {
        Fill();
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Task edits = Task.Run(() =>
        {
            for (int i = 0; !end.IsCancellationRequested; i++)
            {
                Area(0).Add(new Annotation());
                if (i % 3 == 0) Area(0).Remove(Area(0).GetItemsSnapshot().First());
                if (Area(0).Items.Count > 300) foreach (var item in Area(0).GetItemsSnapshot()) Area(0).Remove(item);
            }
        });
        int reads = 0;
        while (!end.IsCancellationRequested)
        {
            Assert.True(reader.Read().Loaded);
            reads++;
        }
        await edits;
        Assert.True(reads > 20, $"{reads} reads");
    }

    /// <summary>Ids and revision are those of the request a client gets the content with.</summary>
    [Fact]
    public async Task It_belongs_to_the_old_status_endpoint()
    {
        Fill();
        using var mediators = new MediatorsScope(sequencer.Mediator);
        using var http = new SequenceHttp();
        JsonNode old = JsonNode.Parse(await http.Client.GetStringAsync("status"))!;
        JsonObject topic = Read();
        Assert.Equal((string)old["Revision"]!, (string)topic["revision"]!);
        Dictionary<string, string> expected = old["Items"]!.AsArray().Select(i => ((string)i!["Id"]!, (string)i["Status"]!))
            .Where(i => i.Item2 != "CREATED").ToDictionary();
        Assert.Equal(expected.OrderBy(i => i.Key), topic["status"]!.AsObject().ToDictionary(i => i.Key, i => (string)i.Value!).OrderBy(i => i.Key));

        foreach (JsonNode? item in old["Items"]!.AsArray())
        {
            JsonObject? values = topic["values"]![(string)item!["Id"]!]?.AsObject();
            foreach (var (name, value) in item.AsObject().Where(v => v.Value != null && v.Key is not ("Id" or "Status" or "RemainingTime")))
            {
                Assert.True(values?[name] != null, $"{name} is missing");
                if (value!.GetValueKind() == System.Text.Json.JsonValueKind.Number) Assert.Equal((double)value, (double)values![name]!, 0.06);
                else Assert.Equal(value.ToJsonString(), values![name]!.ToJsonString());
            }
        }
        // Reading it did not take the ids away from anybody
        Assert.Equal((string)old["Revision"]!, (string)JsonNode.Parse(await http.Client.GetStringAsync("status"))!["Revision"]!);
    }

    [Fact]
    public void A_sequence_of_500_items_stays_small()
    {
        for (int target = 0; target < 25; target++)
        {
            var container = With(new TargetContainer($"Target {target}"), SequenceEntityStatus.FINISHED);
            AddQuietly(container, With(new LoopCondition { Iterations = 20, CompletedIterations = 20 }, SequenceEntityStatus.FINISHED));
            for (int i = 0; i < 19; i++) container.Add(With(new Annotation(), SequenceEntityStatus.FINISHED));
            Area(1).Add(container);
        }
        Read();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 20; i++) reader.Read();
        TimeSpan each = watch.Elapsed / 20;
        string json = Read().ToJsonString();
        output.WriteLine($"{json.Length} characters, {each.TotalMilliseconds:0.0} ms");
        Assert.InRange(json.Length, 10_000, 15_000);
        Assert.True(each < TimeSpan.FromMilliseconds(50), $"{each}");
    }
}

/// <summary>The old endpoints of the sequence.</summary>
internal sealed class SequenceHttp : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly WebServer server;

    public SequenceHttp()
    {
        int port = TestPort.Free();
        server = new WebServer(o => o.WithUrlPrefix($"http://127.0.0.1:{port}/").WithMode(HttpListenerMode.EmbedIO))
            .WithWebApi("/api", m => m.WithController(() => new SequenceController()));
        _ = server.RunAsync(stop.Token);
        while (server.State != WebServerState.Listening) Thread.Sleep(10);
        Client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/api/sequence/"), Timeout = TimeSpan.FromSeconds(10) };
    }

    public HttpClient Client { get; }

    public void Dispose()
    {
        stop.Cancel();
        Client.Dispose();
        server.Dispose();
    }
}
