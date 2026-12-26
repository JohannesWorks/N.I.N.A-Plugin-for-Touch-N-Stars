using System.Collections;
using System.Reflection;
using System.Text.Json.Nodes;
using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.Sequencer.Interfaces.Mediator;
using NINA.WPF.Base.Interfaces.Mediator;
using NINA.WPF.Base.Interfaces.ViewModel;
using NINA.WPF.Base.Model;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using Xunit;
using Xunit.Abstractions;

namespace TouchNStars.Tests.V3;

/// <summary>Images and flats, and all topics of the running work together.</summary>
[Collection(MediatorsCollection.Name)]
public sealed class WorkTopicTests : IDisposable
{
    private const string SavedFile = "2026-12-25_22-25-14_Ha_300.00s_0002.fits";

    private readonly ManualTimeProvider time = new() { ClockSetBy = TimeSpan.FromSeconds(15.5) };
    private readonly FakeRig rig = new();
    private readonly List<string> log = new();
    private readonly LiveState state;
    private readonly ITestOutputHelper output;
    private readonly List<ImageHistoryPoint> history = new();
    private ITopicSource? source;

    public WorkTopicTests(ITestOutputHelper output)
    {
        this.output = output;
        state = new LiveState(new Dictionary<string, bool>(), time, session: "b1f0c2d4e6a8");
    }

    public void Dispose()
    {
        source?.Dispose();
        state.Dispose();
    }

    private ImagesSource Images(IImageHistoryVM? vm = null)
    {
        var images = new ImagesSource(rig.Images.Mediator, rig.Imaging.Mediator, vm ?? InterfaceFake.Create<IImageHistoryVM>((m, _) =>
            m.Name == "get_ObservableImageHistory" ? new AsyncObservableCollection<ImageHistoryPoint>(history) : null), state, log.Add, time);
        source = images;
        return images;
    }

    [Fact]
    public async Task A_picture_that_is_never_saved_is_forgotten_after_a_while()
    {
        rig.Images.Enqueue = (_, _) => Task.CompletedTask;
        ImagesSource images = Images();
        var saving = (System.Collections.ICollection)typeof(ImagesSource)
            .GetField("saving", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(images)!;
        Task<SaveResult> outcome = await images.SaveAsync(FakePicture.Create(), Task.FromResult<IRenderedImage>(null!), new Progress<NINA.Core.Model.ApplicationStatus>(), default);
        Assert.Single(saving);
        time.Advance(TimeSpan.FromMinutes(11));
        await Assert.ThrowsAsync<TimeoutException>(() => outcome);
        Assert.Empty(saving);
    }

    private JsonNode Topics(bool advance = true)
    {
        if (advance) time.Advance(TimeSpan.FromSeconds(1));
        return JsonNode.Parse(state.GetStateJson())!["topics"]!;
    }

    private string Topic(string name) => Topics()[name]!.ToJsonString();

    private static IImageStatistics Statistics() => InterfaceFake.Create<IImageStatistics>((m, _) => m.Name switch
    {
        "get_Mean" => 1250.5,
        "get_Median" => 1240.0,
        "get_StDev" => 310.25,
        "get_Min" => 12,
        "get_Max" => 65535,
        _ => null
    });

    private static ImageSavedEventArgs Image(string name = SavedFile)
    {
        var data = new ImageMetaData();
        data.Image.ImageType = "LIGHT";
        data.Image.RecordedRMS = new RMS { Total = 0.25 };
        data.Image.RecordedRMS.SetScale(2);
        data.Target.Name = "NGC 7000";
        data.Camera.Name = "N.I.N.A. Simulator Camera";
        data.Camera.Temperature = -10;
        data.Camera.Gain = 100;
        data.Camera.Offset = 30;
        data.Telescope.Name = "Refractor";
        data.Focuser.Position = 12003;
        data.Focuser.Temperature = 4.75;
        data.Telescope.FocalLength = 480;
        return new ImageSavedEventArgs
        {
            MetaData = data,
            PathToImage = new Uri(Path.Combine(Path.GetTempPath(), "NGC 7000", name)),
            Filter = "Ha",
            Duration = 300,
            Statistics = Statistics(),
            StarDetectionAnalysis = new StarDetectionAnalysis { DetectedStars = 812, HFR = 2.25, HFRStDev = 0.5 }
        };
    }

    [Fact]
    public async Task A_saved_image_is_an_event_and_the_last_one_of_the_topic()
    {
        Images().Start();
        ContractFixtures.AssertMatches("topics/images.none.json", Topic("images"));

        using EventSubscription events = state.Subscribe();
        await events.Messages.ReadAsync();
        time.ClockSetBy -= TimeSpan.FromSeconds(1); // the one of the topic above
        rig.Images.Save(Image("the first.fits"));
        rig.Images.Save(Image());
        ContractFixtures.AssertMatches("topics/images.last.json", Topic("images"));

        // Both, although the topic only changed once
        var sent = new List<JsonNode>();
        while (events.Messages.TryRead(out string? json)) sent.Add(JsonNode.Parse(json)!);
        JsonNode[] saved = sent.Where(e => (string?)e["type"] == "saved").ToArray();
        Assert.Equal([1L, 2L], saved.Select(e => (long)e["data"]!["number"]!));
        saved[1]["seq"] = 2;
        ContractFixtures.AssertMatches("events/images.saved.json", saved[1].ToJsonString());
        Assert.Empty(log);
    }

    [Fact]
    public void What_an_image_does_not_have_is_left_out()
    {
        Images().Start();
        ImageSavedEventArgs bare = Image();
        bare.MetaData = new ImageMetaData();
        bare.StarDetectionAnalysis = new StarDetectionAnalysis { DetectedStars = -1, HFR = double.NaN, HFRStDev = double.PositiveInfinity };
        bare.Statistics = null;
        bare.Filter = "";
        bare.Duration = double.NaN;
        rig.Images.Save(bare);
        Assert.Equal($$"""{"number":1,"Date":"2026-12-25T21:30:15.5Z","Filename":"{{SavedFile}}","IsBayered":false}""", Topics()["images"]!["last"]!.ToJsonString());

        rig.Images.Save(new ImageSavedEventArgs());
        Assert.Equal(2, (int)Topics()["images"]!["count"]!);
        Assert.Empty(log);
    }

    [Fact]
    public void The_one_before_the_plugin_comes_from_the_history()
    {
        var point = new ImageHistoryPoint(7, Statistics(), "LIGHT");
        point.PopulateProperties(Image());
        typeof(ImageHistoryPoint).GetProperty("dateTime")!.SetValue(point, time.GetUtcNow().LocalDateTime);
        history.Add(new ImageHistoryPoint(6, "LIGHT"));
        history.Add(point);
        Images().Start();
        ContractFixtures.AssertMatches("topics/images.earlier.json", Topic("images"));
        history.Clear();
        ContractFixtures.AssertMatches("topics/images.earlier.json", Topic("images"));

        rig.Images.Save(Image("new.fits"));
        JsonNode topic = Topics()["images"]!;
        Assert.Equal(1, (int)topic["count"]!);
        Assert.Equal("new.fits", (string)topic["last"]!["Filename"]!);
    }

    [Fact]
    public void Nor_does_the_history_make_values_up()
    {
        history.Add(new ImageHistoryPoint(6, "LIGHT"));
        Images().Start();
        JsonObject last = Topics()["images"]!["last"]!.AsObject();
        Assert.All(["FocuserPosition", "Stars", "HFR", "RmsText", "Filename"], field => Assert.False(last.ContainsKey(field), field));
    }

    [Fact]
    public void An_image_saved_before_the_look_back_is_not_replaced_by_an_older_one()
    {
        history.Add(new ImageHistoryPoint(6, "LIGHT"));
        // Saved while the history is being read
        Images(InterfaceFake.Create<IImageHistoryVM>((m, _) =>
        {
            if (m.Name != "get_ObservableImageHistory") return null;
            rig.Images.Save(Image());
            return new AsyncObservableCollection<ImageHistoryPoint>(history);
        })).Start();
        JsonNode topic = Topics()["images"]!;
        Assert.Equal(1, (int)topic["count"]!);
        Assert.Equal(SavedFile, (string?)topic["last"]!["Filename"]);
    }

    [Fact]
    public void A_history_that_cannot_be_read_costs_nothing_else()
    {
        Images(InterfaceFake.Create<IImageHistoryVM>((_, _) => throw new InvalidOperationException("driver gone"))).Start();
        for (int i = 0; i < 3; i++) ContractFixtures.AssertMatches("topics/images.none.json", Topic("images"));
        Assert.Contains("driver gone", Assert.Single(log));
    }

    [Fact]
    public void An_image_that_cannot_be_read_never_reaches_NINA_as_an_exception()
    {
        Images().Start();
        ImageSavedEventArgs broken = Image();
        broken.Statistics = InterfaceFake.Create<IImageStatistics>((_, _) => throw new InvalidOperationException("driver gone"));
        rig.Images.Save(broken);
        rig.Images.Save(null);
        Assert.Contains("driver gone", Assert.Single(log));
        rig.Images.Save(Image());
        Assert.Equal(1, (int)Topics()["images"]!["count"]!);
    }

    [Fact]
    public void Images_saved_side_by_side_all_count()
    {
        Images().Start();
        Parallel.For(0, 200, _ => rig.Images.Save(Image()));
        JsonNode topic = Topics()["images"]!;
        Assert.Equal(200, (int)topic["count"]!);
        Assert.Equal(200, (int)topic["last"]!["number"]!);
    }

    [Fact]
    public void Without_NINAs_handler_it_is_an_error_until_it_is_there()
    {
        rig.Images.HasHandler = false;
        Images().Start();
        Assert.Equal("images.readFailed", (string)Topics()["images"]!["error"]!["code"]!);
        Topics();
        Assert.Single(log);
        rig.Images.HasHandler = true;
        ContractFixtures.AssertMatches("topics/images.none.json", Topic("images"));
        Topics();
        Assert.Equal((1, 1), (rig.Images.Subscribers, rig.Imaging.Subscribers));
        ContractFixtures.AssertMatches("topics/images.error.json", ContractJson.Serialize(TopicError.ReadFailed("images", "driver gone")));
    }

    [Fact]
    public void What_NINA_already_has_is_not_heard_twice_while_the_rest_is_missing()
    {
        rig.Imaging.HasHandler = false;
        Images().Start();
        for (int i = 0; i < 3; i++) Assert.Equal("images.readFailed", (string)Topics()["images"]!["error"]!["code"]!);
        rig.Imaging.HasHandler = true;
        Topics();
        Assert.Equal((1, 1), (rig.Images.Subscribers, rig.Imaging.Subscribers));
        rig.Images.Save(Image());
        Assert.Equal(1, (int)Topics()["images"]!["count"]!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Nothing_is_reported_after_the_end(bool unsubscribingFails)
    {
        Images().Start();
        Topics();
        EventHandler<ImageSavedEventArgs> handler = rig.Images.Handler!;
        rig.Images.UnsubscribingFails = unsubscribingFails;
        source!.Dispose();
        source.Dispose();
        Assert.Equal(unsubscribingFails ? 1 : 0, rig.Images.Subscribers);
        Assert.Equal(unsubscribingFails ? 1 : 0, log.Count);
        using EventSubscription events = state.Subscribe();
        handler(this, Image());
        ContractFixtures.AssertMatches("topics/images.none.json", Topic("images"));
        while (events.Messages.TryRead(out string? json)) Assert.DoesNotContain("saved", json);
    }

    // The flats

    private static FieldInfo Flat(string name) => typeof(FlatWizardService).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>Puts the state of a run into the service, and the old one back in the end.</summary>
    private sealed class FlatRun : IDisposable
    {
        private readonly Dictionary<FieldInfo, object?> before = typeof(FlatWizardService).GetFields(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(f => !f.IsInitOnly && !f.IsLiteral).ToDictionary(f => f, f => f.GetValue(null));

        public FlatRun(params (string Name, object Value)[] fields)
        {
            Set("filterStates", Activator.CreateInstance(Flat("filterStates").FieldType)!);
            foreach (var (name, value) in fields) Set(name, value);
        }

        public static void Set(string name, object? value) => Flat(name).SetValue(null, value);

        public static object Add(params (string Name, object Value)[] fields)
        {
            var states = (IList)Flat("filterStates").GetValue(null)!;
            object filter = Activator.CreateInstance(states.GetType().GetGenericArguments()[0], nonPublic: true)!;
            foreach (var (name, value) in fields) filter.GetType().GetField(name)!.SetValue(filter, value);
            states.Add(filter);
            return filter;
        }

        public void Dispose()
        {
            foreach (var (field, value) in before) field.SetValue(null, value);
        }
    }

    private void StartFlats()
    {
        source = V3Server.CreateWorkSources(rig.Mediators, NoAutofocus(), state, log.Add, time)[2];
        source.Start();
    }

    private static IAutofocusHost NoAutofocus() => new AutofocusHost(MediatorsScope.Create(), "no such folder");

    [Fact]
    public void Flats_match_the_fixtures()
    {
        using var run = new FlatRun();
        FlatRun.Set("runId", null);
        StartFlats();
        ContractFixtures.AssertMatches("topics/flats.idle.json", Topic("flats"));

        foreach (var (name, value) in new (string, object)[]
        {
            ("runId", "3f0c8a5be2d14b7b9f3e5a1c6d7e8f90"), ("mode", "AutoExposure"), ("phase", "flats"), ("running", true), ("darkCount", 10),
            ("currentIndex", 1), ("lastADU", 32110.5), ("lastBitDepth", 16), ("startedAt", ManualTimeProvider.Start)
        }) FlatRun.Set(name, value);
        FlatRun.Add(("FilterId", 0), ("FilterName", "L"), ("State", "success"), ("Completed", 20), ("Count", 20), ("ExposureTime", 1.25), ("Brightness", 40.0),
            ("LastADU", 32750.0), ("DarkState", "pending"), ("DarkCount", 10));
        FlatRun.Add(("FilterId", 1), ("FilterName", "Ha"), ("State", "running"), ("Completed", 7), ("SaveFailed", 1), ("Count", 20), ("DarkState", "pending"), ("DarkCount", 10));
        ContractFixtures.AssertMatches("topics/flats.running.json", Topic("flats"));

        FlatRun.Set("filterStates", Activator.CreateInstance(Flat("filterStates").FieldType));
        foreach (var (name, value) in new (string, object?)[]
        {
            ("phase", "done"), ("running", false), ("darkCount", 0), ("currentIndex", -1), ("lastADU", null),
            ("finishedAt", ManualTimeProvider.Start.AddMinutes(5)), ("runError", "Stopped because a sequence started")
        }) FlatRun.Set(name, value);
        FlatRun.Add(("FilterId", 0), ("FilterName", "L"), ("State", "stopped"), ("Completed", 7), ("Count", 20), ("ExposureTime", 1.25), ("Brightness", 40.0),
            ("LastADU", 32750.0), ("DarkState", "none"));
        ContractFixtures.AssertMatches("topics/flats.finished.json", Topic("flats"));
        ContractFixtures.AssertMatches("topics/flats.error.json", ContractJson.Serialize(TopicError.ReadFailed("flats", "driver gone")));
    }

    [Fact]
    public void Flats_of_eight_filters_stay_small()
    {
        using var run = new FlatRun(("runId", "x"), ("running", true));
        for (int i = 0; i < 8; i++)
        {
            FlatRun.Add(("FilterId", i), ("FilterName", $"Filter {i}"), ("State", "success"), ("ExposureTime", 1.23456789), ("LastADU", 32750.123456789), ("DarkState", "pending"));
        }
        StartFlats();
        string json = Topic("flats");
        output.WriteLine($"{json.Length}");
        Assert.InRange(json.Length, 1000, 3000);
    }

    // All together

    private List<ITopicSource> StartAll(ISequenceMediator sequencer)
    {
        var nina = MediatorsScope.Create(rig.Focuser.Mediator, rig.Images.Mediator, rig.Imaging.Mediator, sequencer);
        List<ITopicSource> all = V3Server.CreateWorkSources(nina, new AutofocusHost(nina, "no such folder"), state, log.Add, time);
        all.ForEach(s => s.Start());
        return all;
    }

    [Theory]
    [InlineData("sequence")]
    [InlineData("autofocus")]
    [InlineData("flats")]
    [InlineData("images")]
    public void One_that_fails_does_not_affect_the_others(string broken)
    {
        using var run = new FlatRun();
        var sequencer = new FakeSequencer(FakeSequencer.Empty()) { Broken = broken == "sequence" };
        rig.Focuser.RegisterFails = broken == "autofocus";
        rig.Images.HasHandler = broken != "images";
        if (broken == "flats") FlatRun.Set("liveADU", (Func<double?>)(() => throw new InvalidOperationException("driver gone")));
        List<ITopicSource> all = StartAll(sequencer.Mediator);
        try
        {
            Topics();
            JsonObject topics = Topics().AsObject();
            Assert.Equal(["autofocus", "flats", "images", "sequence"], topics.Select(t => t.Key).Order());
            Assert.All(topics, topic => Assert.Equal(topic.Key == broken, topic.Value!["error"] != null));
            if (broken != "images") ContractFixtures.AssertMatches($"topics/{broken}.error.json", topics[broken]!.ToJsonString());
            Assert.Contains($"v3: the topic '{broken}'", log[0]);
            // The autofocus asks the sequence as well
            Assert.Equal(broken == "sequence" ? 2 : 1, log.Count);

            sequencer.Broken = rig.Focuser.RegisterFails = false;
            rig.Images.HasHandler = true;
            FlatRun.Set("liveADU", null);
            Assert.All(Topics().AsObject(), topic => Assert.Null(topic.Value!["error"]));
        }
        finally
        {
            all.ForEach(s => s.Dispose());
        }
        Assert.Equal(0, rig.Focuser.ConsumerCount);
        Assert.Equal(0, rig.Images.Subscribers);
    }

    [Fact]
    public void A_quiet_rig_sends_nothing()
    {
        using var run = new FlatRun();
        List<ITopicSource> all = StartAll(new FakeSequencer(FakeSequencer.Empty()).Mediator);
        Topics();
        using EventSubscription events = state.Subscribe();
        for (int i = 0; i < 20; i++) Topics();
        var sent = new List<string>();
        while (events.Messages.TryRead(out string? json)) sent.Add(json);
        Assert.All(sent, e => Assert.Contains("heartbeat", e));
        all.ForEach(s => s.Dispose());
    }
}
