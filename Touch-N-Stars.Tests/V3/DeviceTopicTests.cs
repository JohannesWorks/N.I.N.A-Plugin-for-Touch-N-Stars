using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using NINA.Core.Model.Equipment;
using NINA.Equipment.Equipment;
using NINA.Equipment.Equipment.MyFilterWheel;
using NINA.Equipment.Equipment.MyGuider;
using NINA.Equipment.Interfaces;
using TouchNStars.Server.V3;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using TouchNStars.Server.V3.Platform;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>The topics of all devices as the plugin runs them, on a clock that only the test moves.</summary>
internal sealed class TopicHost : IDisposable
{
    private readonly ManualTimeProvider time = new();
    private readonly List<ITopicSource> sources;

    public TopicHost(FakeRig? rig = null)
    {
        Rig = rig ?? new FakeRig();
        State = new LiveState(V3Platform.Capabilities, time);
        sources = V3Server.CreateSources(Rig.Mediators, State, Log.Add);
    }

    public FakeRig Rig { get; }
    public LiveState State { get; }
    public List<string> Log { get; } = new();

    public TopicHost Start()
    {
        sources.ForEach(source => source.Start());
        return Publish();
    }

    /// <summary>Lets the second pass in which a topic may not change again.</summary>
    public TopicHost Publish()
    {
        time.Advance(TimeSpan.FromSeconds(1));
        return this;
    }

    public void Stop() => sources.ForEach(source => source.Dispose());

    public JsonObject Topics => JsonNode.Parse(State.GetStateJson())!["topics"]!.AsObject();
    public JsonNode this[string topic] => Topics[topic]!;
    public long Seq => (long)JsonNode.Parse(State.GetStateJson())!["seq"]!;

    public void Dispose()
    {
        Stop();
        State.Dispose();
    }
}

public class DeviceTopicTests
{
    public static TheoryData<string> Topics => new(FakeRig.Topics);

    /// <summary>The camera compares itself in <see cref="CameraTopicTests"/>, the guide camera is the same class.</summary>
    public static TheoryData<string, bool> TopicsToCompare
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (string topic in FakeRig.Topics.Where(t => !t.EndsWith("camera")))
            {
                data.Add(topic, true);
                data.Add(topic, false);
            }
            return data;
        }
    }

    // ninaAPI/Utility/CoreUtility.cs: what WriteToResponse serializes with
    private static readonly JsonSerializerOptions NinaApiOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>A topic has one fixture for both platforms, or one for each when they differ.</summary>
    private static string Fixture(string topic, string state)
        => $"topics/{topic}.{state}{(topic is "camera" or "guidecamera" or "focuser" ? "." + ContractFixtures.Platform : "")}.json";

    private static void Disconnect(FakeRig rig, string topic)
    {
        rig.Devices[topic].Use(connected: false);
        if (topic == "camera") rig.Camera.TempChangeRunning = false;
        if (topic == "dome") rig.DomeIsFollowing = rig.DomeIsSynchronized = false;
        if (topic == "guider") rig.GuiderDevice = null;
    }

    /// <summary>With a guide step, which only an event delivers.</summary>
    private static TopicHost ConnectedHost()
    {
        TopicHost host = new TopicHost().Start();
        host.Rig.Guide(0.125, -0.25, -120, 80);
        return host.Publish();
    }

    [Theory, MemberData(nameof(Topics))]
    public void A_connected_device_matches_the_fixture(string topic)
    {
        using TopicHost host = ConnectedHost();
        ContractFixtures.AssertMatches(Fixture(topic, "connected"), host[topic].ToJsonString());
        Assert.Empty(host.Log);
    }

    [Theory, MemberData(nameof(Topics))]
    public void A_disconnected_device_matches_the_fixture(string topic)
    {
        using TopicHost host = ConnectedHost();
        Disconnect(host.Rig, topic);
        host.Rig.Devices[topic].Broadcast();
        host.Publish();
        ContractFixtures.AssertMatches(Fixture(topic, "disconnected"), host[topic].ToJsonString());
        Assert.Empty(host.Log);
    }

    [Theory, MemberData(nameof(Topics))]
    public void A_device_that_was_never_connected_looks_like_a_disconnected_one(string topic)
    {
        var rig = new FakeRig();
        Disconnect(rig, topic);
        using TopicHost host = new TopicHost(rig).Start();
        ContractFixtures.AssertMatches(Fixture(topic, "disconnected"), host[topic].ToJsonString());
    }

    /// <summary>NINA's info after the driver dropped out: it is reset only when the user disconnects or reconnects.</summary>
    [Theory, MemberData(nameof(Topics))]
    public void A_lost_connection_only_turns_Connected_false_and_keeps_the_last_values(string topic)
    {
        using TopicHost host = ConnectedHost();
        JsonObject expected = host[topic].DeepClone().AsObject();
        expected["Connected"] = false;
        // What would be wrong without a device
        string[] leftOut = topic switch
        {
            "mount" => ["TrackingMode", "TrackingRate"],
            "filterwheel" => ["SelectedFilter"],
            "guider" => ["State", "RMSError", "LastGuideStep"],
            _ => []
        };
        foreach (string name in leftOut) Assert.True(expected.Remove(name), name);

        Info(host.Rig, topic).Connected = false;
        host.Rig.Devices[topic].Broadcast();
        host.Publish();
        Assert.True(JsonNode.DeepEquals(expected, host[topic]), host[topic].ToJsonString());
    }

    [Theory, MemberData(nameof(Topics))]
    public void A_device_that_cannot_be_read_only_sets_its_own_topic_to_error_and_recovers(string topic)
    {
        using TopicHost host = ConnectedHost();
        JsonObject before = host.Topics;
        IFakeDevice device = host.Rig.Devices[topic];

        device.Break();
        device.Broadcast();
        device.Broadcast();
        host.Publish();
        ContractFixtures.AssertMatches($"topics/{topic}.error.json", host[topic].ToJsonString());
        Assert.Contains($"'{topic}'", Assert.Single(host.Log));
        AssertOthersUnchanged(topic, before, host.Topics);

        device.Use(connected: true);
        device.Broadcast();
        host.Publish();
        Assert.True(JsonNode.DeepEquals(before[topic], host[topic]), host[topic].ToJsonString());
    }

    [Theory, MemberData(nameof(Topics))]
    public void A_mediator_that_fails_leaves_the_others_alone(string topic)
    {
        var rig = new FakeRig();
        rig.Devices[topic].RegisterFails = true;
        rig.Devices[topic].UnregisterFails = true;
        using TopicHost host = new TopicHost(rig).Start();
        ContractFixtures.AssertMatches($"topics/{topic}.error.json", host[topic].ToJsonString());
        Assert.All(rig.Devices.Where(d => d.Key != topic), d => Assert.Equal(1, d.Value.ConsumerCount));
        Assert.DoesNotContain(host.Topics, t => t.Key != topic && t.Value!["error"] != null);

        host.Stop();
        Assert.All(rig.Devices.Values, d => Assert.Equal(0, d.ConsumerCount));
    }

    private static void AssertOthersUnchanged(string topic, JsonObject before, JsonObject after)
    {
        Assert.Equal(before.Select(t => t.Key).Order(), after.Select(t => t.Key).Order());
        Assert.All(before.Where(t => t.Key != topic), t => Assert.True(JsonNode.DeepEquals(t.Value, after[t.Key]), t.Key));
    }

    private static DeviceInfo Info(FakeRig rig, string topic)
        => (DeviceInfo)rig.Devices[topic].GetType().GetProperty("Info")!.GetValue(rig.Devices[topic])!;

    [Theory, MemberData(nameof(TopicsToCompare))]
    public void Every_field_of_the_ninaAPI_is_there_with_the_same_value(string topic, bool connected)
    {
        using TopicHost host = ConnectedHost();
        if (!connected)
        {
            Disconnect(host.Rig, topic);
            host.Rig.Devices[topic].Broadcast();
            host.Publish();
        }
        DeviceInfo info = Info(host.Rig, topic);
        JsonObject old = JsonSerializer.SerializeToNode(info, info.GetType(), NinaApiOptions)!.AsObject();
        JsonObject ours = host[topic].AsObject();

        // What the ninaAPI adds to NINA's info or replaces
        switch (topic)
        {
            case "mount":
                if (connected) old["TrackingMode"] = "Custom";
                // Deliberately different: no empty objects, and the time of the mount as UTC
                foreach (string name in new[] { "TrackingRate", "PrimaryAxisRates", "SecondaryAxisRates", "UTCDate" })
                {
                    Assert.Equal(connected, ours.ContainsKey(name));
                    old.Remove(name);
                    ours.Remove(name);
                }
                foreach (string position in connected ? new[] { "Coordinates", "TargetCoordinates" } : [])
                {
                    AssertSameMoment(old[position]!["DateTime"]!, ours[position]!["DateTime"]!);
                    old[position]!.AsObject().Remove("DateTime");
                    ours[position]!.AsObject().Remove("DateTime");
                }
                break;
            case "filterwheel":
                if (connected) old["SelectedFilter"] = new JsonObject { ["Name"] = "Ha", ["Id"] = 1 };
                old["AvailableFilters"] = JsonNode.Parse("""[{"Name":"L","Id":0},{"Name":"Ha","Id":1}]""");
                break;
            case "dome":
                old["IsFollowing"] = connected;
                old["IsSynchronized"] = connected;
                break;
            case "guider":
                if (!connected) break;
                old["State"] = "Guiding";
                old["LastGuideStep"] = JsonNode.Parse("""{"RADistanceRaw":0.125,"DECDistanceRaw":-0.25,"RADuration":-120,"DECDuration":80}""");
                break;
        }

        Assert.Equal(old.Select(f => f.Key).Order(), ours.Select(f => f.Key).Order());
        Assert.All(old, f => Assert.True(JsonNode.DeepEquals(f.Value, ours[f.Key]), $"{f.Key}: {f.Value} became {ours[f.Key]}"));
    }

    private static void AssertSameMoment(JsonNode old, JsonNode ours)
    {
        Assert.Equal(old.AsObject().Select(f => f.Key).Order(), ours.AsObject().Select(f => f.Key).Order());
        Assert.All(ours.AsObject(), f => Assert.EndsWith("Z", (string)f.Value!));
        Assert.All(ours.AsObject(), f => Assert.Equal(DateTimeOffset.Parse((string)old[f.Key]!), DateTimeOffset.Parse((string)f.Value!)));
    }

    /// <summary>Otherwise the comparison above would not notice a value that is not copied.</summary>
    [Theory, MemberData(nameof(TopicsToCompare))]
    public void The_sample_of_a_connected_device_sets_every_field(string topic, bool _)
    {
        DeviceInfo info = Info(new FakeRig(), topic);
        object untouched = Activator.CreateInstance(info.GetType())!;
        // The one weather value a real station often does not have
        Assert.All(info.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.Name != "SkyQuality"),
            p => Assert.False(Equals(p.GetValue(info), p.GetValue(untouched)), p.Name));
    }

    [Fact]
    public void Values_that_are_not_a_number_are_written_by_name()
    {
        var rig = new FakeRig();
        rig.Mount.Info.Altitude = double.NaN;
        rig.Focuser.Info.Temperature = double.NaN;
        rig.Rotator.Info.Position = float.NaN;
        rig.Dome.Info.Azimuth = double.NaN;
        rig.Weather.Info.Temperature = double.PositiveInfinity;
        rig.Guider.Info.RMSError = new RMSError(double.NaN, 0, 0, 0, 0, 1);
        rig.Switch.Info.ReadonlySwitches = new(new List<ISwitch> { new FakeSwitch(0, "Sensor", double.NaN) });
        using TopicHost host = new TopicHost(rig).Start();

        Assert.Equal("NaN", (string)host["mount"]["Altitude"]!);
        Assert.Equal("NaN", (string)host["focuser"]["Temperature"]!);
        Assert.Equal("NaN", (string)host["rotator"]["Position"]!);
        Assert.Equal("NaN", (string)host["dome"]["Azimuth"]!);
        Assert.Equal("", (string)host["dome"]["AzimuthDMS"]!);
        Assert.Equal("Infinity", (string)host["weather"]["Temperature"]!);
        Assert.Equal("NaN", (string)host["guider"]["RMSError"]!["RA"]!["Pixel"]!);
        Assert.Equal("NaN", (string)host["switch"]["ReadonlySwitches"]![0]!["Value"]!);
    }

    [Theory, MemberData(nameof(Topics))]
    public void A_topic_is_a_copy_of_the_moment_and_the_same_instance_again_is_still_a_change(string topic)
    {
        using TopicHost host = ConnectedHost();
        JsonObject before = host.Topics;
        IFakeDevice device = host.Rig.Devices[topic];
        var actions = (IList<string>)Info(host.Rig, topic).GetType().GetProperty("SupportedActions")!.GetValue(Info(host.Rig, topic))!;

        // Changed after the callback but before the topic is written down
        device.Broadcast();
        actions.Add("Added later");
        Info(host.Rig, topic).Name = "Renamed later";
        host.Publish();
        Assert.True(JsonNode.DeepEquals(before[topic], host[topic]));

        device.Broadcast();
        host.Publish();
        Assert.Equal("Renamed later", (string)host[topic]["Name"]!);
        Assert.Contains("Added later", host[topic]["SupportedActions"]!.AsArray().Select(a => (string)a!));
        AssertOthersUnchanged(topic, before, host.Topics);
    }

    [Fact]
    public void Contents_NINA_changes_in_place_are_copied_too()
    {
        using TopicHost host = ConnectedHost();
        JsonObject before = host.Topics;
        FakeRig rig = host.Rig;
        foreach (string topic in new[] { "mount", "switch", "filterwheel" }) rig.Devices[topic].Broadcast();
        rig.Mount.Info.Coordinates.RA = 1;
        rig.Mount.Info.PrimaryAxisRates.Clear();
        rig.Mount.Info.TrackingModes.Clear();
        ((FakeSwitch)rig.Switch.Info.WritableSwitches[1]).Value = 0;
        ((FakeSwitch)rig.Switch.Info.WritableSwitches[1]).TargetValue = 0;
        rig.FilterWheel.Info.SelectedFilter.Name = "Renamed";
        host.Publish();
        Assert.All(new[] { "mount", "switch", "filterwheel" }, t => Assert.True(JsonNode.DeepEquals(before[t], host[t]), t));
    }

    [Theory, MemberData(nameof(Topics))]
    public void A_change_while_nobody_is_connected_is_in_the_state_of_the_next_client(string topic)
    {
        using TopicHost host = ConnectedHost();
        long seq = host.Seq;
        Disconnect(host.Rig, topic);
        host.Rig.Devices[topic].Broadcast();
        host.Publish();

        using EventSubscription client = host.State.Subscribe();
        Assert.True(client.Messages.TryRead(out string? hello));
        Assert.Equal(seq + 1, (long)JsonNode.Parse(hello!)!["seq"]!);
        Assert.False((bool)host[topic]["Connected"]!);
        Assert.False(client.Messages.TryRead(out _));
    }

    [Theory, MemberData(nameof(Topics))]
    public void A_poll_without_a_change_is_no_event_and_a_change_is_exactly_one(string topic)
    {
        using TopicHost host = ConnectedHost();
        long seq = host.Seq;
        for (int i = 0; i < 5; i++)
        {
            host.Rig.Devices[topic].Broadcast();
            host.Publish();
        }
        Assert.Equal(seq, host.Seq);

        for (int i = 0; i < 5; i++)
        {
            Info(host.Rig, topic).Name = $"Name {i}";
            host.Rig.Devices[topic].Broadcast();
        }
        host.Publish();
        Assert.Equal(seq + 1, host.Seq);
        Assert.Equal("Name 4", (string)host[topic]["Name"]!);
    }

    [Fact]
    public void Everything_is_unregistered_when_the_plugin_stops()
    {
        using TopicHost host = ConnectedHost();
        FakeRig rig = host.Rig;
        int Subscriptions() => rig.ProfileSubscribers + rig.FollowerSubscribers + rig.GuideStepSubscribers + rig.GuiderDevice!.Subscribers + rig.FilterSubscribers;
        Assert.All(rig.Devices.Values, d => Assert.Equal(1, d.ConsumerCount));
        Assert.Equal(5, Subscriptions());
        var guider = rig.Guider.Consumers.Single();
        var filterWheel = rig.FilterWheel.Consumers.Single();
        long seq = host.Seq;

        host.Stop();
        Assert.All(rig.Devices.Values, d => Assert.Equal(0, d.ConsumerCount));
        Assert.Equal(0, Subscriptions());

        // NINA copies the list of consumers before it calls them, so one more call may be on its way
        guider.UpdateDeviceInfo(new GuiderInfo());
        filterWheel.UpdateDeviceInfo(FakeRig.ConnectedFilterWheel());
        rig.EditFilters(filters => filters.Add(new FilterInfo("OIII", 0, 2)));
        host.Publish();
        Assert.Equal(0, Subscriptions());
        Assert.Equal(seq, host.Seq);
        Assert.Empty(host.Log);
        host.Stop(); // twice is harmless
        Assert.Empty(host.Log);
    }

    [Fact]
    public void A_failure_when_leaving_an_event_does_not_keep_the_consumer_registered()
    {
        using TopicHost host = ConnectedHost();
        host.Rig.UnsubscribingFails = true;
        host.Stop();
        Assert.All(host.Rig.Devices, d => Assert.True(d.Value.ConsumerCount == 0, d.Key));
        Assert.Equal(3, host.Log.Count); // guider, dome, filterwheel
    }

    [Fact]
    public void A_mediator_without_a_handler_has_no_topic_until_NINA_has_created_it()
    {
        var rig = new FakeRig();
        rig.Guider.HasHandler = false;
        using TopicHost host = new TopicHost(rig).Start();
        Assert.False(host.Topics.ContainsKey("guider"));
        rig.GuiderDevice!.Become("Looping"); // nobody listens yet
        host.Publish();
        Assert.False(host.Topics.ContainsKey("guider"));

        rig.Guider.HasHandler = true;
        rig.Guider.Broadcast();
        host.Publish();
        Assert.Equal("Looping", (string)host["guider"]["State"]!);
        Assert.Empty(host.Log);
    }

#if PINS
    [Fact]
    public void The_guide_camera_and_the_camera_are_two_topics()
    {
        using TopicHost host = ConnectedHost();
        host.Rig.GuideCamera.Info.Temperature = 21;
        host.Rig.GuideCamera.Broadcast();
        host.Publish();
        Assert.Equal(21, (double)host["guidecamera"]["Temperature"]!);
        Assert.Equal(-9.8, (double)host["camera"]["Temperature"]!);
        Assert.True((bool)host["camera"]["TempChangeRunning"]!);
        Assert.False((bool)host["guidecamera"]["TempChangeRunning"]!);
    }
#else
    [Fact]
    public void NINA_has_no_guide_camera_and_says_so()
    {
        using TopicHost host = ConnectedHost();
        Assert.False(host.Topics.ContainsKey("guidecamera"));
        Assert.False(V3Platform.Capabilities["guideCamera"]);
    }
#endif

    // --- mount ---

    [Fact]
    public void The_clock_of_the_mount_is_UTC_whatever_the_driver_calls_it()
    {
        var utc = new DateTime(2026, 7, 1, 20, 0, 0, DateTimeKind.Utc);
        foreach (DateTime time in new[] { utc, DateTime.SpecifyKind(utc, DateTimeKind.Unspecified), utc.ToLocalTime() })
        {
            var rig = new FakeRig();
            rig.Mount.Info.UTCDate = time;
            using TopicHost host = new TopicHost(rig).Start();
            Assert.Equal("2026-07-01T20:00:00Z", (string)host["mount"]["UTCDate"]!);
        }
    }

    [Theory]
    [InlineData(TrackingMode.Sidereal)]
    [InlineData(TrackingMode.Stopped)]
    public void The_tracking_mode_is_the_one_of_the_rate(TrackingMode mode)
    {
        var rig = new FakeRig();
        rig.Mount.Info.TrackingRate = new TrackingRate { TrackingMode = mode };
        using TopicHost host = new TopicHost(rig).Start();
        Assert.Equal(mode.ToString(), (string)host["mount"]["TrackingMode"]!);
        Assert.Equal($$"""{"TrackingMode":"{{mode}}"}""", host["mount"]["TrackingRate"]!.ToJsonString());
    }

    // --- filterwheel ---

    private static string[] FilterNames(TopicHost host) =>
        host["filterwheel"]["AvailableFilters"]!.AsArray().Select(f => (string)f!["Name"]!).ToArray();

    [Fact]
    public void Filters_changed_in_the_profile_arrive_without_a_poll()
    {
        using TopicHost host = ConnectedHost();
        host.Rig.EditFilters(filters => filters.Add(new FilterInfo("OIII", 0, 2)));
        host.Publish();
        Assert.Equal(["L", "Ha", "OIII"], FilterNames(host));

        host.Rig.EditFilters(filters => filters[0].Name = "Lum");
        host.Publish();
        Assert.Equal(["Lum", "Ha", "OIII"], FilterNames(host));

        host.Rig.EditFilters(filters => filters.RemoveAt(1));
        host.Publish();
        Assert.Equal(["Lum", "OIII"], FilterNames(host));
    }

    [Fact]
    public void Another_profile_brings_its_own_filters()
    {
        using TopicHost host = ConnectedHost();
        var old = host.Rig.FilterSettings;
        host.Rig.ChangeProfile(FakeRig.Filters("R", "G", "B"));
        host.Publish();
        Assert.Equal(["R", "G", "B"], FilterNames(host));

        long seq = host.Seq;
        FakeRig.Edit(old, filters => filters.Clear());
        host.Publish();
        Assert.Equal(seq, host.Seq);
        host.Rig.EditFilters(filters => filters.RemoveAt(0));
        host.Publish();
        Assert.Equal(["G", "B"], FilterNames(host));
    }

    [Fact]
    public void A_filter_that_is_not_known_is_left_out()
    {
        using TopicHost host = ConnectedHost();
        host.Rig.FilterWheel.Info.SelectedFilter = null;
        host.Rig.FilterWheel.Broadcast();
        host.Publish();
        Assert.False(host["filterwheel"].AsObject().ContainsKey("SelectedFilter"));

        host.Rig.FilterWheel.Use(true);
        host.Rig.FilterWheel.Info.Connected = false; // as the ninaAPI does, whatever NINA still holds
        host.Rig.FilterWheel.Broadcast();
        host.Publish();
        Assert.False(host["filterwheel"].AsObject().ContainsKey("SelectedFilter"));
    }

    /// <summary>Another thread changes the list between counting and copying, which ToArray does one after the other.</summary>
    private sealed class ChangingFilters(int changes, Action<List<FilterInfo>> change) : ICollection<FilterInfo>
    {
        private readonly List<FilterInfo> filters = [new("L", 0, 0), new("Ha", 0, 1), new("OIII", 0, 2)];

        public int Count
        {
            get
            {
                int count = filters.Count;
                if (changes-- > 0) change(filters);
                return count;
            }
        }

        public void CopyTo(FilterInfo[] array, int arrayIndex) => filters.CopyTo(array, arrayIndex);
        public IEnumerator<FilterInfo> GetEnumerator() => filters.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        public bool IsReadOnly => true;
        public bool Contains(FilterInfo item) => throw new NotSupportedException();
        public void Add(FilterInfo item) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
        public bool Remove(FilterInfo item) => throw new NotSupportedException();
    }

    [Fact]
    public void Filters_that_change_during_the_copy_are_copied_again()
    {
        var growing = new ChangingFilters(2, filters => filters.Add(new FilterInfo("New", 0, (short)filters.Count)));
        Assert.Equal(["L", "Ha", "OIII", "New", "New"], new FilterWheelTopic(new FilterWheelInfo(), growing).AvailableFilters.Select(f => f.Name));

        var shrinking = new ChangingFilters(2, filters => filters.RemoveAt(filters.Count - 1));
        Assert.Equal(["L"], new FilterWheelTopic(new FilterWheelInfo(), shrinking).AvailableFilters.Select(f => f.Name));
    }

    [Fact]
    public void Filters_that_keep_changing_are_an_error_after_a_few_attempts()
    {
        var growing = new ChangingFilters(1000, filters => filters.Add(new FilterInfo("New", 0, 9)));
        Assert.Throws<ArgumentException>(() => new FilterWheelTopic(new FilterWheelInfo(), growing));
    }

    // --- switch ---

    [Fact]
    public void Switches_that_change_are_a_change_of_the_topic()
    {
        using TopicHost host = ConnectedHost();
        FakeRig rig = host.Rig;
        ((FakeSwitch)rig.Switch.Info.ReadonlySwitches[0]).Value = 11.5;
        rig.Switch.Broadcast();
        host.Publish();
        Assert.Equal(11.5, (double)host["switch"]["ReadonlySwitches"]![0]!["Value"]!);

        rig.Switch.Info.WritableSwitches = new(new List<IWritableSwitch> { new FakeSwitch(7, "Port 8", 0) });
        rig.Switch.Broadcast();
        host.Publish();
        Assert.Equal(7, (int)Assert.Single(host["switch"]["WritableSwitches"]!.AsArray())!["Id"]!);
    }

    // --- dome ---

    [Theory]
    [InlineData(nameof(IDomeFollower.IsFollowing))]
    [InlineData(nameof(IDomeFollower.IsSynchronized))]
    public void The_dome_follower_reports_its_changes_without_a_poll(string property)
    {
        using TopicHost host = ConnectedHost();
        Assert.True((bool)host["dome"][property]!);
        host.Rig.DomeIsFollowing = property != nameof(IDomeFollower.IsFollowing);
        host.Rig.DomeIsSynchronized = property != nameof(IDomeFollower.IsSynchronized);
        host.Rig.ReportFollower(property);
        host.Publish();
        Assert.False((bool)host["dome"][property]!);
    }

    // --- guider ---

    [Theory]
    [InlineData("Paused")]
    [InlineData("LostLock")]
    [InlineData("Stopped")]
    public void A_guider_that_stops_guiding_is_noticed_without_a_guide_step(string state)
    {
        using TopicHost host = ConnectedHost();
        host.Rig.GuiderDevice!.Become(state);
        host.Publish();
        Assert.Equal(state, (string)host["guider"]["State"]!);
    }

    [Fact]
    public void A_state_read_before_a_change_never_replaces_the_one_after_it()
    {
        using TopicHost host = ConnectedHost();
        FakeGuiderDevice device = host.Rig.GuiderDevice!;
        using var reading = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        device.WhileReading = () =>
        {
            device.WhileReading = null;
            reading.Set();
            goOn.Wait(TimeSpan.FromSeconds(20));
        };

        var mediator = new Thread(host.Rig.Guider.Broadcast) { IsBackground = true }; // has read "Guiding"
        mediator.Start();
        Assert.True(reading.Wait(TimeSpan.FromSeconds(20)));
        var guider = new Thread(() => device.Become("Paused")) { IsBackground = true };
        guider.Start();
        guider.Join(TimeSpan.FromMilliseconds(500)); // without a lock it is through long before
        goOn.Set();
        Assert.True(mediator.Join(TimeSpan.FromSeconds(20)) && guider.Join(TimeSpan.FromSeconds(20)));

        host.Publish();
        Assert.Equal("Paused", (string)host["guider"]["State"]!);
    }

    [Fact]
    public void A_guider_that_is_not_connected_has_no_state_yet()
    {
        var rig = new FakeRig();
        rig.Guider.Info.Connected = false; // NINA holds the guider while it is still connecting
        using TopicHost host = new TopicHost(rig).Start();
        rig.GuiderDevice!.Become("Looping");
        host.Publish();
        Assert.False(host["guider"].AsObject().ContainsKey("State"));
    }

    [Fact]
    public void Guide_steps_within_a_second_are_one_event_with_the_last_one()
    {
        using TopicHost host = ConnectedHost();
        host.Rig.Guide(1, 1, 1, 1);
        host.Publish();
        long seq = host.Seq;
        for (int i = 2; i <= 10; i++) host.Rig.Guide(i, i, i, i);
        host.Publish();
        Assert.Equal(seq + 1, host.Seq);
        Assert.Equal(10, (double)host["guider"]["LastGuideStep"]!["RADistanceRaw"]!);
    }

    [Fact]
    public void Another_guider_starts_without_the_last_step_of_the_old_one()
    {
        using TopicHost host = ConnectedHost();
        FakeRig rig = host.Rig;
        FakeGuiderDevice old = rig.GuiderDevice!;
        Disconnect(rig, "guider");
        rig.Guider.Broadcast();
        Assert.Equal(0, old.Subscribers);

        rig.GuiderDevice = new FakeGuiderDevice();
        rig.Guider.Use(true);
        rig.Guider.Broadcast();
        host.Publish();
        Assert.False(host["guider"].AsObject().ContainsKey("LastGuideStep"));

        rig.GuiderDevice.Become("Calibrating");
        host.Publish();
        Assert.Equal("Calibrating", (string)host["guider"]["State"]!);
        Assert.Equal(1, rig.GuideStepSubscribers);
    }
}
