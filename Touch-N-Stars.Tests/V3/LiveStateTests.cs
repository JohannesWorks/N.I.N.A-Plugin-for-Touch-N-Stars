using System.Collections;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using TouchNStars.Server.V3.Core;
using Xunit;

namespace TouchNStars.Tests.V3;

public class LiveStateTests
{
    private static readonly IReadOnlyDictionary<string, bool> NoCapabilities = new Dictionary<string, bool>();

    private readonly ManualTimeProvider time = new();

    private LiveState NewState(int clientQueueSize = LiveState.DefaultClientQueueSize, Action<string>? log = null)
        => new(NoCapabilities, time, log, clientQueueSize, session: "abc123");

    private static List<JsonNode> Drain(EventSubscription client)
    {
        var messages = new List<JsonNode>();
        while (client.Messages.TryRead(out string? message)) messages.Add(JsonNode.Parse(message)!);
        return messages;
    }

    private static List<JsonNode> DrainEvents(EventSubscription client)
        => Drain(client).Where(m => (string?)m["type"] != "heartbeat").ToList();

    private static long Seq(JsonNode message) => (long)message["seq"]!;

    [Fact]
    public void Numbers_go_up_by_one_and_are_the_same_for_all_clients()
    {
        using LiveState state = NewState();
        using EventSubscription first = state.Subscribe();
        using EventSubscription second = state.Subscribe();

        state.Set("camera", new { Connected = true });
        state.Raise("images", "saved", new { Id = 1 });
        state.Set("mount", new { Connected = true });
        time.Run();
        state.Raise("images", "saved", new { Id = 2 });
        time.Run();

        List<JsonNode> events = DrainEvents(first);
        Assert.Equal([1L, 2L, 3L, 4L], events.Select(Seq));
        Assert.Equal(events.Select(e => e.ToJsonString()), DrainEvents(second).Select(e => e.ToJsonString()));
    }

    [Fact]
    public void A_state_contains_the_last_event()
    {
        using LiveState state = NewState();
        state.Set("camera", new { Temperature = -9.8 });
        time.Run();

        JsonNode json = JsonNode.Parse(state.GetStateJson())!;
        Assert.Equal("abc123", (string?)json["session"]);
        Assert.Equal(1, Seq(json));
        Assert.Equal(-9.8, (double)json["topics"]!["camera"]!["Temperature"]!);
    }

    /// <summary>Runs an action while the state is being written.</summary>
    private sealed class CapabilitiesThatAreReadSlowly : IReadOnlyDictionary<string, bool>
    {
        public Action? Meanwhile { get; set; }

        public IEnumerator<KeyValuePair<string, bool>> GetEnumerator()
        {
            Meanwhile?.Invoke();
            return NoCapabilities.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public int Count => 0;
        public IEnumerable<string> Keys => [];
        public IEnumerable<bool> Values => [];
        public bool this[string key] => throw new KeyNotFoundException();
        public bool ContainsKey(string key) => false;
        public bool TryGetValue(string key, out bool value) => value = false;
    }

    [Fact]
    public void An_event_while_the_state_is_written_is_not_half_in_it()
    {
        var capabilities = new CapabilitiesThatAreReadSlowly();
        using var state = new LiveState(capabilities, time);
        state.Set("camera", new { Connected = true });
        time.Run();
        int events = 0;
        capabilities.Meanwhile = () =>
        {
            events++;
            state.Set("mount", new { Connected = true });
            time.Run();
        };

        JsonNode json = JsonNode.Parse(state.GetStateJson())!;
        Assert.Equal(1, events);
        Assert.Equal(1, Seq(json));
        Assert.Equal(["camera"], json["topics"]!.AsObject().Select(t => t.Key));

        capabilities.Meanwhile = null;
        json = JsonNode.Parse(state.GetStateJson())!;
        Assert.Equal(2, Seq(json));
        Assert.Equal(["camera", "mount"], json["topics"]!.AsObject().Select(t => t.Key));
    }

    [Fact]
    public void A_snapshot_keeps_its_number_and_its_topics_when_the_state_goes_on()
    {
        StateSnapshot first = StateSnapshot.Empty.Next("camera", "1");
        StateSnapshot second = first.Next("camera", "2").Next("mount", "3").Next("images", null!);

        Assert.Equal((1L, true, false), (first.Seq, first.Contains("camera", "1"), first.Contains("mount", "3")));
        Assert.Equal((4L, true, true), (second.Seq, second.Contains("camera", "2"), second.Contains("mount", "3")));
    }

    [Fact]
    public void The_same_content_is_no_event()
    {
        using LiveState state = NewState();
        using EventSubscription client = state.Subscribe();
        for (int i = 0; i < 5; i++)
        {
            state.Set("camera", new { Connected = true });
            time.Advance(TimeSpan.FromSeconds(2));
        }
        Assert.Single(DrainEvents(client));
    }

    [Fact]
    public void Fast_changes_are_sent_once_per_second_and_end_with_the_last_value()
    {
        using LiveState state = NewState();
        using EventSubscription client = state.Subscribe();

        // 25 changes in 2.5 s
        for (int i = 0; i < 25; i++)
        {
            state.Set("camera", new { Value = i });
            time.Run();
            time.Advance(TimeSpan.FromMilliseconds(100));
        }
        time.Advance(TimeSpan.FromSeconds(3));

        List<JsonNode> events = DrainEvents(client);
        Assert.Equal([0, 9, 19, 24], events.Select(e => (int)e["data"]!["Value"]!).ToArray());
        Assert.Equal(24, (int)JsonNode.Parse(state.GetStateJson())!["topics"]!["camera"]!["Value"]!);
    }

    private sealed class ContentThatIsReadSlowly(Action meanwhile)
    {
        public int Value
        {
            get
            {
                meanwhile();
                return 1;
            }
        }
    }

    [Fact]
    public void A_value_that_arrives_while_the_previous_one_is_published_is_not_lost()
    {
        using LiveState state = NewState();
        using EventSubscription client = state.Subscribe();
        state.Set("camera", new ContentThatIsReadSlowly(() => state.Set("camera", new { Value = 2 })));
        time.Run();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([1, 2], DrainEvents(client).Select(e => (int)e["data"]!["Value"]!));
    }

    [Fact]
    public void A_one_time_event_during_a_run_does_not_wait_for_a_topic_that_is_held_back()
    {
        using LiveState state = NewState();
        using EventSubscription client = state.Subscribe();
        state.Set("camera", new { Value = 1 });
        time.Run();
        state.Set("camera", new { Value = 2 }); // has to wait for a second
        state.Set("mount", new ContentThatIsReadSlowly(() => state.Raise("images", "saved", null!)));
        time.Run(); // the clock stands still

        Assert.Equal(["camera changed", "mount changed", "images saved"], DrainEvents(client).Select(e => $"{e["topic"]} {e["type"]}"));
    }

    [Fact]
    public void A_change_that_is_taken_back_within_the_second_is_no_event()
    {
        using LiveState state = NewState();
        using EventSubscription client = state.Subscribe();
        state.Set("camera", new { Value = 1 });
        time.Run();
        state.Set("camera", new { Value = 2 });
        time.Advance(TimeSpan.FromMilliseconds(100));
        state.Set("camera", new { Value = 1 });
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Single(DrainEvents(client));
    }

    [Fact]
    public void One_topic_does_not_hold_back_another()
    {
        using LiveState state = NewState();
        using EventSubscription client = state.Subscribe();
        state.Set("camera", new { Value = 1 });
        time.Run();
        state.Set("camera", new { Value = 2 });
        state.Set("mount", new { Value = 1 });
        time.Run();
        Assert.Equal(["camera", "mount"], DrainEvents(client).Select(e => (string?)e["topic"]));
    }

    [Fact]
    public void One_time_events_are_never_merged_or_held_back()
    {
        using LiveState state = NewState();
        using EventSubscription client = state.Subscribe();
        for (int i = 0; i < 50; i++) state.Raise("images", "saved", new { Same = true });
        time.Run();

        List<JsonNode> events = DrainEvents(client);
        Assert.Equal(50, events.Count);
        Assert.All(events, e => Assert.Equal("saved", (string?)e["type"]));
    }

    [Fact]
    public void A_heartbeat_comes_at_once_and_every_five_seconds_without_using_a_number()
    {
        using LiveState state = NewState();
        state.Raise("images", "saved", null!);
        time.Run();
        using EventSubscription client = state.Subscribe();
        ContractFixtures.AssertMatches("events/heartbeat.json", client.Messages.TryRead(out string? first) ? first : "null");

        time.Advance(TimeSpan.FromSeconds(4.9));
        Assert.Empty(Drain(client));
        time.Advance(TimeSpan.FromSeconds(10.2));
        List<JsonNode> beats = Drain(client);
        Assert.Equal(3, beats.Count);
        Assert.All(beats, b => Assert.Equal(1, Seq(b)));

        state.Raise("images", "saved", null!);
        time.Run();
        Assert.Equal(2, Seq(Assert.Single(Drain(client))));
    }

    /// <summary>A heartbeat with a higher number than the last event tells a client that it missed something.</summary>
    [Fact]
    public void A_heartbeat_never_has_a_higher_number_than_the_events_sent_before_it()
    {
        using LiveState state = NewState();
        using EventSubscription client = state.Subscribe();
        for (int i = 0; i < 60; i++)
        {
            state.Set("camera", new { i });
            if (i % 7 == 0) state.Raise("images", "saved", new { i });
            time.Advance(TimeSpan.FromMilliseconds(400));
        }

        long last = 0;
        int beats = 0;
        foreach (JsonNode message in Drain(client))
        {
            if ((string?)message["type"] == "heartbeat") beats++;
            else last++;
            Assert.Equal(last, Seq(message));
        }
        Assert.Equal(5, beats); // the first one and four in 24 s
    }

    [Fact]
    public void A_client_with_a_full_queue_is_ended_without_a_gap_and_the_others_go_on()
    {
        using LiveState state = NewState(clientQueueSize: 5);
        using EventSubscription slow = state.Subscribe();
        using EventSubscription fast = state.Subscribe();
        var received = new List<long>();
        for (int i = 0; i < 20; i++)
        {
            state.Raise("images", "saved", new { i });
            time.Run();
            received.AddRange(DrainEvents(fast).Select(Seq));
        }

        Assert.True(slow.Overflow.IsCompleted);
        Assert.False(fast.Overflow.IsCompleted);
        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), received);
        // What the slow client still gets is complete up to the point where its stream ends.
        Assert.Equal([1L, 2L, 3L, 4L], DrainEvents(slow).Select(Seq));
        Assert.True(slow.Messages.Completion.IsCompleted);
    }

    [Fact]
    public void Every_start_has_its_own_session()
    {
        using var one = new LiveState(NoCapabilities, time);
        using var two = new LiveState(NoCapabilities, time);
        Assert.NotEmpty(one.Session);
        Assert.NotEqual(one.Session, two.Session);
    }

    [Fact]
    public void Content_that_cannot_be_serialized_becomes_an_error_and_spares_the_other_topics()
    {
        var log = new List<string>();
        using LiveState state = NewState(log: log.Add);
        state.Set("camera", new { Broken = new Func<int>(() => 1) });
        state.Set("mount", new { Connected = true });
        time.Run();

        JsonNode topics = JsonNode.Parse(state.GetStateJson())!["topics"]!;
        Assert.Equal("camera.readFailed", (string?)topics["camera"]!["error"]!["code"]);
        Assert.True((bool)topics["mount"]!["Connected"]!);
        Assert.Single(log);
    }

    [Fact]
    public void After_the_end_nothing_is_accepted_and_clients_are_released()
    {
        LiveState state = NewState();
        EventSubscription client = state.Subscribe();
        state.Dispose();
        state.Set("camera", new { Connected = true });
        state.Raise("images", "saved", null!);
        time.Advance(TimeSpan.FromSeconds(10));

        Assert.Empty(DrainEvents(client));
        Assert.True(client.Messages.Completion.IsCompleted);
        Drain(client);
        EventSubscription late = state.Subscribe();
        Drain(late);
        Assert.True(late.Messages.Completion.IsCompleted);
    }

    [Fact]
    public async Task Concurrent_producers_leave_no_gap()
    {
        const int Producers = 8, PerProducer = 500;
        using var state = new LiveState(NoCapabilities, clientQueueSize: 10_000);
        using EventSubscription client = state.Subscribe();

        await Task.WhenAll(Enumerable.Range(0, Producers).Select(p => Task.Run(() =>
        {
            for (int i = 0; i < PerProducer; i++)
            {
                state.Raise("images", "saved", new { p, i });
                state.Set("topic" + p, new { i });
            }
        })));

        var events = new List<JsonNode>();
        while (events.Count(e => (string?)e["type"] == "saved") < Producers * PerProducer
            || Enumerable.Range(0, Producers).Any(p => (int?)events.LastOrDefault(e => (string?)e["topic"] == "topic" + p)?["data"]?["i"] != PerProducer - 1))
        {
            JsonNode message = await Next(client);
            if ((string?)message["type"] != "heartbeat") events.Add(message);
        }

        Assert.Equal(Enumerable.Range(1, events.Count).Select(i => (long)i), events.Select(Seq));
        // The events of one producer stay in the order they were raised.
        foreach (var group in events.Where(e => (string?)e["type"] == "saved").GroupBy(e => (int)e["data"]!["p"]!))
        {
            Assert.Equal(Enumerable.Range(0, PerProducer), group.Select(e => (int)e["data"]!["i"]!));
        }
    }

    /// <summary>What CONTRACT.md tells the app to do under "Connecting", many times while everything changes.</summary>
    [Fact]
    public async Task Connecting_as_the_contract_says_never_misses_or_repeats_a_change()
    {
        const int Topics = 3000;
        using var state = new LiveState(NoCapabilities, clientQueueSize: 10_000);

        // Every topic is new, so nothing is held back and the state changes all the time.
        Task producer = Task.Run(async () =>
        {
            for (int i = 0; i < Topics; i++)
            {
                state.Set("t" + i, new { i });
                if (i % 20 == 0) await Task.Delay(1);
            }
        });

        var clients = Enumerable.Range(0, 40).Select(n => Task.Run(async () =>
        {
            await Task.Delay(n * 3);
            using EventSubscription client = state.Subscribe();
            Assert.Equal("heartbeat", (string?)(await Next(client))["type"]);
            JsonNode snapshot = JsonNode.Parse(state.GetStateJson())!;
            long seq = Seq(snapshot);
            var topics = snapshot["topics"]!.AsObject().Select(t => t.Key).ToHashSet();
            Assert.Equal(seq, topics.Count);

            while (topics.Count < Topics)
            {
                JsonNode message = await Next(client);
                if (Seq(message) <= seq) continue;
                Assert.NotEqual("heartbeat", (string?)message["type"]); // would be a gap
                Assert.Equal(++seq, Seq(message));
                Assert.True(topics.Add((string)message["topic"]!), "applied twice");
            }
        })).ToList();

        await producer;
        await Task.WhenAll(clients);
    }

    private static async Task<JsonNode> Next(EventSubscription client)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        return JsonNode.Parse(await client.Messages.ReadAsync(timeout.Token))!;
    }
}
