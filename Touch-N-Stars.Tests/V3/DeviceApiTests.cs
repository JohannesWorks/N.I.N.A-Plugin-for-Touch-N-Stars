using System.Net;
using System.Reflection;
using EmbedIO;
using EmbedIO.WebApi;
using System.Text;
using System.Text.Json.Nodes;
using NINA.Core.Model.Equipment;
using NINA.Equipment.Equipment.MyFilterWheel;
using NINA.Equipment.Equipment.MyFocuser;
using NINA.Equipment.Equipment.MyRotator;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Core.Utility.WindowService;
using NINA.Sequencer.Interfaces.Mediator;
using NINA.WPF.Base.Utility.AutoFocus;
using TouchNStars.Server.Infrastructure;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>A driver with settings of its own, like those of PINS.</summary>
internal sealed class SettingsDriver() : FakeDriver("Simulator")
{
    public double StepSize => 1.25;
    public bool IsStalled => false;
    public string[] MotorSpeeds => ["Fast", "Slow"];
    public bool BeepOnMove { get; set; } = true;
    public double HeatingTemperature { get; set; } = 20.5;
    public float Backlash { get; set; } = 1.5f;
    public int Position { get; set; } = 1;
    public double BoardTemperature => throw new InvalidOperationException("no sensor");

    public string MotorSpeed
    {
        get => throw new InvalidOperationException("driver gone");
        set => throw new InvalidOperationException("driver gone");
    }

    public int Calls;
    public void ClearStall() => Calls++;
    public void ResetPosition() => Calls++;
    public void Calibrate() => Calls++;
}

/// <summary>Filter wheel, focuser, rotator and what all commands have in common.</summary>
[Collection(HostCollection.Name)]
public sealed class DeviceApiTests : IAsyncLifetime
{
    private RigApi api = null!;
    private FakeRig Rig => api.Rig;

    public async Task InitializeAsync() => api = await RigApi.StartAsync();
    public async Task DisposeAsync() => await api.DisposeAsync();

    private static void AssertFixture(string code, int status, (int Status, JsonNode Body) answer)
    {
        Assert.Equal(status, answer.Status);
        ContractFixtures.AssertMatches($"errors/{code}.json", answer.Body.ToJsonString());
    }

    private static void AssertFixture(string code, JsonNode job)
    {
        Assert.Equal("failed", (string?)job["state"]);
        ContractFixtures.AssertMatches($"errors/{code}.json", job["error"]!.ToJsonString());
    }

    /// <summary>NINA's answer to a move that goes on until the test ends it or it is canceled.</summary>
    private sealed class Moving<T>(T whenCanceled)
    {
        public TaskCompletionSource<T> End = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<object?> Targets { get; } = new();
        public int Canceled;

        public async Task<T> Run(object? target, object? token)
        {
            lock (Targets) Targets.Add(target);
            TaskCompletionSource<T> end = End;
            await using CancellationTokenRegistration _ = ((CancellationToken)token!).Register(() =>
            {
                Interlocked.Increment(ref Canceled);
                end.TrySetResult(whenCanceled);
            });
            return await end.Task;
        }
    }

    public static IEnumerable<object[]> Commands => Directory.GetFiles(ContractFixtures.Path("commands"), "*.json")
        .Select(file => System.IO.Path.GetFileNameWithoutExtension(file)).Where(IsTestedHere).Select(name => new object[] { name });

    /// <summary>Areas with tests of their own send their commands there.</summary>
    private static bool IsTestedHere(string name) => name is not "focuser.lastReport" && name.Split('.')[0] is "filterwheel" or "focuser" or "rotator" or "dome" or "switch" or "jobs"
        || name is "camera.connect" or "camera.connectChosen" or "camera.devices" or "camera.disconnect" or "camera.rescan";

    /// <summary>Whatever the contract shows is sent as it is, to a rig on which it works.</summary>
    [Theory]
    [MemberData(nameof(Commands))]
    public async Task The_commands_match_the_fixtures(string name)
    {
        Rig.FilterWheel.Driver = new SettingsDriver();
        if (name is not ("focuser.stop" or "rotator.stop" or "rotator.reverse")) Rig.Focuser.Driver = Rig.Rotator.Driver = new SettingsDriver();
        FakeConnection camera = Rig.Camera.Connection;
        if (name.StartsWith("camera."))
        {
            Rig.Camera.Use(false);
            camera.Selected = camera.Listed[1];
        }
        if (name.StartsWith("jobs."))
        {
            var moving = new Moving<int>(-1);
            Rig.Focuser.Command = (method, args) => method.Name == "MoveFocuser" ? moving.Run(args![0], args[1]) : null;
            await api.StartJob("focuser/move", new() { ["position"] = 12500 });
        }

        JsonNode fixture = ContractFixtures.Read($"commands/{name}.json");
        var request = new HttpRequestMessage(new HttpMethod((string)fixture["method"]!), ((string)fixture["path"]!).Replace("b1f0c2d4e6a8", api.Session).TrimStart('/'));
        if (fixture["body"] is { } body) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await api.Http.SendAsync(request);
        JsonNode answer = JsonNode.Parse((await response.Content.ReadAsStringAsync()).Replace(api.Session, "b1f0c2d4e6a8"))!;
        if (ContractFixtures.Platform == "nina" && name is "focuser.reverse" or "focuser.maxStep")
        {
            Assert.Equal(501, (int)response.StatusCode);
            if (name == "focuser.reverse") ContractFixtures.AssertMatches("errors/focuser.notSupported.json", answer.ToJsonString());
            return;
        }
        if (name == "jobs.read") answer["startedAt"] = "2026-12-25T21:30:00Z";
        Assert.True((int)fixture["status"]! == (int)response.StatusCode, answer.ToJsonString());
        Assert.True(JsonNode.DeepEquals(fixture["answer"], answer), answer.ToJsonString());
    }

    public static IEnumerable<object[]> NeedsConnection =>
    [
        ["filterwheel/change-filter", """{"filter":1}"""], ["filterwheel/calibrate", "{}"],
        ["focuser/move", """{"position":1}"""], ["focuser/stop", "{}"], ["focuser/autofocus", "{}"], ["focuser/clear-stall", "{}"],
        ["focuser/reset-position", "{}"], ["PUT focuser/reverse", """{"enabled":true}"""], ["PUT focuser/max-step", """{"maxStep":5}"""],
        ["PUT focuser/settings", """{"name":"BeepOnMove","value":true}"""], ["GET focuser/settings", "{}"],
        ["rotator/move", """{"position":1}"""], ["rotator/move-mechanical", """{"position":1}"""], ["rotator/stop", "{}"],
        ["PUT rotator/reverse", """{"enabled":true}"""], ["rotator/reset-position", "{}"],
        ["dome/open", "{}"], ["dome/close", "{}"], ["dome/slew", """{"azimuth":1}"""], ["dome/park", "{}"], ["dome/home", "{}"],
        ["dome/sync", "{}"], ["dome/stop", "{}"], ["PUT dome/following", """{"enabled":true}"""], ["PUT dome/following", """{"enabled":false}"""],
        ["PUT switch/value", """{"id":1,"value":1}"""]
    ];

    [Theory]
    [MemberData(nameof(NeedsConnection))]
    public async Task Without_a_connection_a_command_is_refused_at_once(string address, string body)
    {
        string[] parts = address.Split(' ');
        string path = parts[^1], topic = path.Split('/')[0];
        Rig.Devices[topic].Use(false);
        List<string> commands = Record(topic);
        var answer = await api.Send(parts.Length > 1 ? parts[0] : "POST", path, JsonNode.Parse(body)!.AsObject());
        RigApi.AssertError(answer, 409, $"{topic}.notConnected", "The device is not connected");
        Assert.Empty(commands);
        Assert.Empty((await api.State())["topics"]!["jobs"]!.AsArray());
    }

    /// <summary>Everything NINA is told to do with the device.</summary>
    private List<string> Record(string topic)
    {
        var commands = new List<string>();
        Func<System.Reflection.MethodInfo, object?[]?, object?> record = (method, _) =>
        {
            if (!method.IsSpecialName) commands.Add(method.Name);
            return null;
        };
        switch (topic)
        {
            case "filterwheel": Rig.FilterWheel.Command = record; break;
            case "focuser": Rig.Focuser.Command = record; break;
            case "rotator": Rig.Rotator.Command = record; break;
            case "dome": Rig.Dome.Command = record; break;
            case "switch": Rig.Switch.Command = record; break;
        }
        return commands;
    }

    [Theory]
    [InlineData("POST", "filterwheel/change-filter", "{}")]
    [InlineData("POST", "filterwheel/change-filter", """{"filter":-1}""")]
    [InlineData("POST", "filterwheel/change-filter", """{"filter":1.5}""")]
    [InlineData("POST", "filterwheel/change-filter", """{"filter":"Ha"}""")]
    [InlineData("POST", "filterwheel/remove-filter", "{}")]
    [InlineData("POST", "focuser/move", "{}")]
    [InlineData("POST", "focuser/move", """{"position":null}""")]
    [InlineData("POST", "focuser/move", """{"position":-1}""")]
    [InlineData("POST", "focuser/move", """{"position":2147483648}""")]
    [InlineData("PUT", "focuser/reverse", "{}")]
    [InlineData("PUT", "focuser/reverse", """{"enabled":"yes"}""")]
    [InlineData("PUT", "focuser/max-step", """{"maxStep":0}""")]
    [InlineData("PUT", "focuser/settings", """{"value":1}""")]
    [InlineData("PUT", "focuser/settings", """{"name":"BeepOnMove"}""")]
    [InlineData("PUT", "focuser/settings", """{"name":"BeepOnMove","value":null}""")]
    [InlineData("PUT", "focuser/settings", """{"name":"BeepOnMove","value":{"a":1}}""")]
    [InlineData("POST", "rotator/move", """{"position":"NaN"}""")]
    [InlineData("POST", "rotator/move", """{"position":360.5}""")]
    [InlineData("POST", "rotator/move-mechanical", """{"position":-361}""")]
    [InlineData("POST", "dome/slew", """{"azimuth":-0.5}""")]
    [InlineData("POST", "dome/slew", """{"azimuth":"NaN"}""")]
    [InlineData("PUT", "dome/following", "{}")]
    [InlineData("PUT", "switch/value", """{"id":1}""")]
    [InlineData("PUT", "switch/value", """{"value":1}""")]
    [InlineData("PUT", "switch/value", """{"id":1,"value":"NaN"}""")]
    [InlineData("PUT", "switch/value", """{"id":1,"value":"Infinity"}""")]
    [InlineData("PUT", "switch/value", """{"id":40000,"value":1}""")]
    [InlineData("POST", "dome/open", """{"requestId":""}""")]
    [InlineData("POST", "dome/open", """{"requestId":null}""")]
    public async Task A_value_that_is_missing_or_never_possible_is_refused(string method, string path, string body)
    {
        List<string> commands = Record(path.Split('/')[0]);
        RigApi.AssertError(await api.Send(method, path, JsonNode.Parse(body)!.AsObject()), 400, "request.invalid");
        Assert.Empty(commands);
    }

    [Theory]
    [InlineData("PUT", "focuser/move", "POST")]
    [InlineData("GET", "dome/open", "POST")]
    [InlineData("POST", "switch/value", "PUT")]
    [InlineData("DELETE", "camera/connect", "POST")]
    [InlineData("POST", "camera/devices", "GET")]
    [InlineData("POST", "focuser/settings", "GET,PUT")]
    [InlineData("POST", "jobs/1", "DELETE,GET")]
    public async Task A_wrong_method_is_told_the_allowed_ones(string method, string path, string allowed)
    {
        using HttpResponseMessage response = await api.Http.SendAsync(new HttpRequestMessage(new HttpMethod(method), $"api/v3/{path}"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(allowed.Split(','), response.Content.Headers.Allow.Order());
    }

    [Theory]
    [InlineData("filterwheel/change-filter", """{"filter":1}""")]
    [InlineData("focuser/move", """{"position":1}""")]
    [InlineData("focuser/autofocus", "{}")]
    [InlineData("rotator/move", """{"position":1}""")]
    [InlineData("rotator/move-mechanical", """{"position":1}""")]
    public async Task What_the_plugin_does_itself_keeps_the_devices_from_being_taken_away(string path, string body)
    {
        api.BusyReason = "The end-of-night shutdown is running";
        string topic = path.Split('/')[0];
        List<string> commands = Record(topic);
        RigApi.AssertError(await api.Post(path, JsonNode.Parse(body)!.AsObject()), 409, $"{topic}.busy", "The end-of-night shutdown is running");
        Assert.Empty(commands);
    }

    [Theory]
    [InlineData("POST", "dome/close", "{}")]
    [InlineData("POST", "dome/park", "{}")]
    [InlineData("PUT", "switch/value", """{"id":1,"value":0}""")]
    public async Task Nothing_keeps_the_roof_or_a_switch(string method, string path, string body)
    {
        api.BusyReason = "The end-of-night shutdown is running";
        RunSequence();
        StartForeignAutofocus();
        Assert.Equal(202, (await api.Send(method, path, JsonNode.Parse(body)!.AsObject())).Status);
    }

    private static readonly FieldInfo Sequence = typeof(Mediators).GetField(nameof(Mediators.Sequence))!;

    /// <summary>It holds the camera all the time, as NINA's does.</summary>
    private void RunSequence()
    {
        Rig.Camera.CaptureBlock = "the sequence";
        Sequence.SetValue(Rig.Mediators, InterfaceFake.Create<ISequenceMediator>((method, _) => method.Name == "IsAdvancedSequenceRunning" ? true : null));
    }

    [Fact]
    public async Task A_running_simple_sequence_counts_like_the_advanced_one()
    {
        var sequencer = new FakeSequencer();
        Sequence.SetValue(Rig.Mediators, sequencer.Mediator);
        Rig.Camera.CaptureBlock = "the sequence";
        RigApi.AssertError(await api.Post("focuser/autofocus"), 409, "camera.busy", "Something else in NINA takes pictures");
        sequencer.Simple.IsRunning = true;
        RigApi.AssertSucceeded(await api.RunJob("focuser/autofocus"));
        Assert.Equal("the sequence", Rig.Camera.CaptureBlock);
    }

    /// <summary>By NINA, an old app or a sequence.</summary>
    private void StartForeignAutofocus() => Rig.Focuser.Consumers.ToList().ForEach(consumer => consumer.AutoFocusRunStarting());

    /// <summary>The user focuses by hand while the sequence waits for an answer.</summary>
    [Theory]
    [InlineData("filterwheel/change-filter", """{"filter":1}""")]
    [InlineData("focuser/move", """{"position":1}""")]
    [InlineData("focuser/autofocus", "{}")]
    [InlineData("rotator/move", """{"position":1}""")]
    public async Task A_running_sequence_keeps_nobody_from_focusing(string path, string body)
    {
        RunSequence();
        Rig.FilterWheel.Command = (method, args) => method.Name == "ChangeFilter" ? Task.FromResult((FilterInfo)args![0]!) : null;
        JsonNode job = await api.RunJob(path, JsonNode.Parse(body)!.AsObject());
        Assert.True((string?)job["state"] == "succeeded", job.ToJsonString());
        Assert.Equal("the sequence", Rig.Camera.CaptureBlock);
    }

    [Fact]
    public async Task An_autofocus_of_anybody_keeps_what_would_disturb_it_but_never_stop()
    {
        var driver = new SettingsDriver();
        Rig.FilterWheel.Driver = driver;
        List<string> commands = Record("focuser");
        StartForeignAutofocus();
        foreach (string address in new[]
        {
            "focuser/move", "focuser/autofocus", "filterwheel/change-filter", "filterwheel/calibrate", "rotator/move", "rotator/move-mechanical",
            "PUT focuser/reverse", "PUT focuser/max-step", "PUT rotator/reverse", "PUT filterwheel/settings"
        })
        {
            string path = address.Split(' ')[^1];
            JsonNode value = path.EndsWith("settings") ? 5 : 1;
            var body = new JsonObject { ["position"] = 1, ["filter"] = 1, ["enabled"] = true, ["maxStep"] = 5, ["name"] = "Speed", ["value"] = value };
            var answer = await api.Send(address.StartsWith("PUT") ? "PUT" : "POST", path, body);
            // This wheel does not have the setting
            if (path == "filterwheel/settings") RigApi.AssertError(answer, 501, "filterwheel.notSupported");
            else RigApi.AssertError(answer, 409, $"{path.Split('/')[0]}.busy", "An autofocus is running");
        }
        Assert.Empty(commands);
        Assert.Equal(0, driver.Calls);
        Rig.Focuser.Driver = driver;
        RigApi.AssertError(await api.Post("focuser/reset-position"), 409, "focuser.busy", "An autofocus is running");
        RigApi.AssertError(await api.Put("focuser/settings", new() { ["name"] = "BeepOnMove", ["value"] = false }), 409, "focuser.busy");
        Assert.True(driver.BeepOnMove);

        Rig.Focuser.Driver = Rig.FocuserDriver.Focuser();
        Assert.Equal(200, (await api.Post("focuser/stop")).Status);
        Assert.Equal(200, (await api.Post("rotator/stop")).Status);
        Assert.Equal(["Halt"], Rig.FocuserDriver.Calls);
        Assert.Equal(["Halt"], Rig.RotatorDriver.Calls);
    }

    // Filter wheel

    [Fact]
    public async Task The_filter_is_changed_by_its_position()
    {
        object? asked = null;
        Rig.EditFilters(filters => (filters[0].Position, filters[1].Position) = (1, 0));
        Rig.FilterWheel.Command = (method, args) => method.Name == "ChangeFilter" ? Task.FromResult((FilterInfo)(asked = args![0])!) : null;
        RigApi.AssertSucceeded(await api.RunJob("filterwheel/change-filter", new() { ["filter"] = 1 }), """{"filter":1}""");
        Assert.Equal("L", ((FilterInfo)asked!).Name);
        AssertFixture("filterwheel.noSuchFilter", 409, await api.Post("filterwheel/change-filter", new() { ["filter"] = 7 }));
    }

    [Fact]
    public async Task A_wheel_that_does_not_get_there_is_an_error()
    {
        // As NINA's: it returns what was selected before
        Rig.FilterWheel.Command = (method, _) => method.Name == "ChangeFilter" ? Task.FromResult(Rig.FilterSettings.FilterWheelFilters[0]) : null;
        AssertFixture("filterwheel.notReached", await api.RunJob("filterwheel/change-filter", new() { ["filter"] = 1 }));
        Rig.FilterWheel.Command = (method, _) =>
        {
            if (method.Name != "ChangeFilter") return null;
            Rig.FilterWheel.Use(false);
            return Task.FromResult<FilterInfo?>(null);
        };
        RigApi.AssertFailed(await api.RunJob("filterwheel/change-filter", new() { ["filter"] = 1 }), "filterwheel.notConnected");
    }

    [Fact]
    public async Task The_filter_chosen_last_wins_without_disturbing_the_change_before()
    {
        var moving = new Moving<FilterInfo?>(null);
        Rig.FilterWheel.Command = (method, args) => method.Name == "ChangeFilter" ? moving.Run(((FilterInfo)args![0]!).Position, args[1]) : null;
        string first = await api.StartJob("filterwheel/change-filter", new() { ["filter"] = 1 });
        await RigApi.Until(() => moving.Targets.Count == 1);
        string second = await api.StartJob("filterwheel/change-filter", new() { ["filter"] = 0 });
        await Task.Delay(200);
        Assert.Single(moving.Targets);
        TaskCompletionSource<FilterInfo?> firstEnd = moving.End;
        moving.End = new(TaskCreationOptions.RunContinuationsAsynchronously);
        firstEnd.SetResult(Rig.FilterSettings.FilterWheelFilters[1]);
        RigApi.AssertSucceeded(await api.Ended(first), """{"filter":1}""");
        await RigApi.Until(() => moving.Targets.Count == 2);
        moving.End.SetResult(Rig.FilterSettings.FilterWheelFilters[0]);
        RigApi.AssertSucceeded(await api.Ended(second), """{"filter":0}""");
        Assert.Equal(new object?[] { (short)1, (short)0 }, moving.Targets);
    }

    [Theory]
    [InlineData(true, 409)]
    [InlineData(false, 202)]
    public async Task With_offsets_the_focuser_belongs_to_the_filter_change(bool offsets, int status)
    {
        Rig.FocuserSettings.UseFilterWheelOffsets = offsets;
        var moving = new Moving<FilterInfo?>(null);
        Rig.FilterWheel.Command = (method, args) => method.Name == "ChangeFilter" ? moving.Run(args![0], args[1]) : null;
        string id = await api.StartJob("filterwheel/change-filter", new() { ["filter"] = 1 });
        Assert.Equal(status, (await api.Post("focuser/move", new() { ["position"] = 5 })).Status);
        RigApi.AssertError(await api.Post("filterwheel/remove-filter", new() { ["filter"] = 1 }), 409, "filterwheel.busy");
        await api.Send("DELETE", $"jobs/{id}");
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_offsets_a_filter_change_waits_for_the_focuser(bool offsets)
    {
        Rig.FocuserSettings.UseFilterWheelOffsets = offsets;
        var focuser = new Moving<int>(0);
        Rig.Focuser.Command = (method, args) => method.Name == "MoveFocuser" ? focuser.Run(args![0], args[1]) : null;
        bool turned = false;
        Rig.FilterWheel.Command = (method, args) =>
        {
            if (method.Name != "ChangeFilter") return null;
            turned = true;
            return Task.FromResult((FilterInfo?)args![0]);
        };
        string move = await api.StartJob("focuser/move", new() { ["position"] = 5 });
        string change = await api.StartJob("filterwheel/change-filter", new() { ["filter"] = 1 });
        await Task.Delay(300);
        Assert.Equal(!offsets, turned);
        await api.Send("DELETE", $"jobs/{move}");
        RigApi.AssertSucceeded(await api.Ended(change), """{"filter":1}""");
        Assert.True(turned);
    }

    [Fact]
    public async Task Filters_are_added_at_the_end_and_removed_by_position()
    {
        Rig.FilterWheel.Use(false); // belongs to the profile, so also without a wheel
        SynchronizationContext.SetSynchronizationContext(null);
        Assert.Equal("""{"filter":2}""", (await api.Post("filterwheel/add-filter")).Body.ToJsonString());
        Assert.Equal(200, (await api.Post("filterwheel/remove-filter", new() { ["filter"] = 0 })).Status);
        Assert.Equal([("Ha", 0), ("Filter3", 1)], Rig.FilterSettings.FilterWheelFilters.Select(filter => (filter.Name, (int)filter.Position)));
        Assert.Equal(200, (await api.Post("filterwheel/remove-filter", new() { ["filter"] = 1, ["requestId"] = "same" })).Status);
        Assert.Equal(200, (await api.Post("filterwheel/remove-filter", new() { ["filter"] = 1, ["requestId"] = "same" })).Status);
        AssertNoFilter(await api.Post("filterwheel/remove-filter", new() { ["filter"] = 1 }));
        Assert.Equal(200, (await api.Post("filterwheel/remove-filter", new() { ["filter"] = 0 })).Status);
        Assert.Empty(Rig.FilterSettings.FilterWheelFilters);
        Assert.Equal("""{"filter":0}""", (await api.Post("filterwheel/add-filter")).Body.ToJsonString());

        static void AssertNoFilter((int, JsonNode) answer) => RigApi.AssertError(answer, 409, "filterwheel.noSuchFilter");
    }

    // Focuser

    [Fact]
    public async Task The_focuser_reports_where_it_got_to()
    {
        Rig.Focuser.Command = (method, _) => method.Name == "MoveFocuser" ? Task.FromResult(60000) : null;
        RigApi.AssertSucceeded(await api.RunJob("focuser/move", new() { ["position"] = 70000 }), """{"position":60000}""");
        Rig.Focuser.Command = (method, _) => method.Name == "MoveFocuser" ? Task.FromResult(-1) : null;
        AssertFixture("focuser.notReached", await api.RunJob("focuser/move", new() { ["position"] = 12500 }));
        Rig.Focuser.Command = (method, _) => method.Name == "MoveFocuser" ? throw new InvalidOperationException("driver gone") : null;
        AssertFixture("focuser.failed", await api.RunJob("focuser/move", new() { ["position"] = 12500 }));
    }

    [Fact]
    public async Task The_last_report_of_an_autofocus_is_read_from_the_newest_file()
    {
        AssertFixture("focuser.noReport", 404, await api.Send("GET", "focuser/last-report"));

        string folder = Directory.CreateTempSubdirectory("tns-af").FullName;
        try
        {
            await using RigApi other = await RigApi.StartAsync(autofocusReports: folder);
            string path = Path.Combine(folder, "a.json");
            string report = Newtonsoft.Json.JsonConvert.SerializeObject(new AutoFocusReport
            {
                Timestamp = new DateTime(2026, 12, 25, 21, 33, 0, DateTimeKind.Utc),
                Temperature = 4.75,
                Filter = "L",
                Method = "STARHFR",
                Fitting = "HYPERBOLIC",
                InitialFocusPoint = new() { Position = 12050 },
                CalculatedFocusPoint = new() { Position = 12003, Value = 2.1013 },
                MeasurePoints = [new() { Position = 11900, Value = 4.0125, Error = 0.3512 }, new() { Position = 12000, Value = 2.105, Error = 0.2001 }],
                Intersections = new() { HyperbolicMinimum = new() { Position = 12003, Value = 2.1013 }, QuadraticMinimum = new() { Position = 12001, Value = 2.105 } },
                Fittings = new() { Hyperbolic = "y = 2.1013 * cosh(asinh((12003.25 - x) / 61.5))", Quadratic = "y = 0.0001877 * x^2 + -4.5052 * x + 27033.3" },
                RSquares = new() { Hyperbolic = 0.9987, Quadratic = 0.9654 }
            });
            await File.WriteAllTextAsync(path, report);
            (int status, JsonNode body) = await other.Send("GET", "focuser/last-report");
            Assert.Equal(200, status);
            Assert.True(JsonNode.DeepEquals(ContractFixtures.Read("commands/focuser.lastReport.json")["answer"], body), body.ToJsonString());

            // NINA is just writing it
            await File.WriteAllTextAsync(path, report[..50]);
            Task<(int Status, JsonNode Body)> reading = other.Send("GET", "focuser/last-report");
            await Task.Delay(150);
            await File.WriteAllTextAsync(path, report);
            Assert.Equal(200, (await reading).Status);

            await File.WriteAllTextAsync(path, "damaged");
            RigApi.AssertError(await other.Send("GET", "focuser/last-report"), 500, "focuser.failed");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_newer_target_replaces_the_one_before()
    {
        var moving = new Moving<int>(-1);
        Rig.Focuser.Command = (method, args) => method.Name == "MoveFocuser" ? moving.Run(args![0], args[1]) : null;
        string first = await api.StartJob("focuser/move", new() { ["position"] = 100 });
        await RigApi.Until(() => moving.Targets.Count == 1);
        moving.End = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string second = await api.StartJob("focuser/move", new() { ["position"] = 200 });
        Assert.Equal("canceled", (string?)(await api.Ended(first))["state"]);
        await RigApi.Until(() => moving.Targets.Count == 2);
        moving.End.SetResult(200);
        RigApi.AssertSucceeded(await api.Ended(second), """{"position":200}""");
        Assert.Equal(new object?[] { 100, 200 }, moving.Targets);
    }

    [Fact]
    public async Task Stop_ends_the_move_and_halts_the_focuser_whoever_moves_it()
    {
        var moving = new Moving<int>(-1);
        Rig.Focuser.Command = (method, args) => method.Name == "MoveFocuser" ? moving.Run(args![0], args[1]) : null;
        string id = await api.StartJob("focuser/move", new() { ["position"] = 100 });
        await RigApi.Until(() => moving.Targets.Count == 1);
        Assert.Equal(200, (await api.Post("focuser/stop")).Status);
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
        Assert.Single(Rig.Focuser.Connection.HaltFocuserCommand.Presses);
        Assert.Equal(["Halt"], Rig.FocuserDriver.Calls);

        // Somebody else in NINA moves it, and sends it on its way again a moment later
        api.BusyReason = "The end-of-night shutdown is running";
        var halted = System.Diagnostics.Stopwatch.StartNew();
        Rig.FocuserDriver.WhenStopped = halted.Restart;
        Rig.FocuserDriver.Moving = () => halted.Elapsed > TimeSpan.FromSeconds(1);
        RigApi.AssertError(await api.Post("focuser/stop"), 409, "focuser.busy");
        Assert.Equal(["Halt", "Halt"], Rig.FocuserDriver.Calls);

        Rig.FocuserDriver.Moving = () => false;
        Assert.Equal(200, (await api.Post("focuser/stop")).Status);
        Rig.FocuserDriver.WhenStopped = () => throw new InvalidOperationException("driver gone");
        AssertFixture("focuser.failed", 500, await api.Post("focuser/stop"));
        Assert.Equal(4, Rig.Focuser.Connection.HaltFocuserCommand.Presses.Count);

        using var end = new ManualResetEventSlim();
        Rig.FocuserDriver.WhenStopped = () => end.Wait(TimeSpan.FromSeconds(30));
        Task<(int Status, JsonNode Body)> hanging = api.Post("focuser/stop");
        await RigApi.Until(() => Rig.Focuser.Connection.HaltFocuserCommand.Presses.Count == 5);
        Assert.False(hanging.IsCompleted);
        end.Set();
        Assert.Equal(200, (await hanging).Status);
    }

    [Fact]
    public async Task A_focuser_that_is_disconnected_while_it_moves_says_so()
    {
        Rig.Focuser.Command = (method, _) =>
        {
            if (method.Name != "MoveFocuser") return null;
            Rig.Focuser.Use(false);
            throw new NullReferenceException();
        };
        RigApi.AssertFailed(await api.RunJob("focuser/move", new() { ["position"] = 5 }), "focuser.notConnected");
    }

    [Fact]
    public async Task An_autofocus_runs_in_a_window_of_NINA_and_uses_focuser_camera_and_wheel()
    {
        var moving = new Moving<AutoFocusReport?>(null);
        Rig.Autofocus.Run = (filter, token) => moving.Run(filter?.Name, token);
        string id = await api.StartJob("focuser/autofocus");
        await RigApi.Until(() => moving.Targets.Count == 1);
        Assert.Equal(new object?[] { "Ha" }, moving.Targets);
        Assert.True(DataContainer.afRun);
        Assert.True(AutofocusStarter.IsActive);
        Assert.NotNull(Rig.Camera.CaptureBlock);
        // Also if the log says something that looks like the end
        DataContainer.afRun = false;
        Assert.True(Server.Controllers.AutofocusController.IsAutofocusRunning());
        Assert.Contains("autofocus", Server.Services.ImagingActivity.BusyReason(Server.Services.RigDevices.Focuser));
        RigApi.AssertError(await api.Post("rotator/move", new() { ["position"] = 5 }), 409, "rotator.busy");
        AssertFixture("focuser.busy", 409, await api.Post("focuser/autofocus"));
        RigApi.AssertError(await api.Post("focuser/move", new() { ["position"] = 5 }), 409, "focuser.busy");
        RigApi.AssertError(await api.Post("filterwheel/change-filter", new() { ["filter"] = 1 }), 409, "filterwheel.busy");
        Assert.Equal(200, (await api.Post("focuser/stop")).Status);
        Rig.FocuserDriver.Moving = () => true;
        RigApi.AssertError(await api.Post("focuser/stop"), 409, "focuser.busy", "focuser.autofocus moves the focuser again; cancel that job");
        Assert.Equal("running", (string?)(await api.Job(id))["state"]);
        moving.End.SetResult(new AutoFocusReport());
        RigApi.AssertSucceeded(await api.Ended(id));
        await RigApi.Until(() => !AutofocusStarter.IsActive);
        Assert.Null(Rig.Camera.CaptureBlock);
        Assert.Equal(["Show", "DelayedClose"], Rig.Autofocus.WindowCalls);
    }

    [Fact]
    public async Task The_old_start_of_a_sequence_is_refused_until_the_autofocus_has_cleaned_up()
    {
        var cleanedUp = new TaskCompletionSource<AutoFocusReport?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Rig.Autofocus.Run = (_, _) => cleanedUp.Task;
        string id = await api.StartJob("focuser/autofocus");
        await RigApi.Until(() => Rig.Camera.CaptureBlock != null);
        await api.Send("DELETE", $"jobs/{id}");

        int starts = 0;
        using var mediators = new MediatorsScope(InterfaceFake.Create<ISequenceMediator>((method, _) =>
        {
            if (method.Name == "StartAdvancedSequence") starts++;
            return method.Name == "get_Initialized" ? true : null;
        }));
        using var stop = new CancellationTokenSource();
        string url = $"http://127.0.0.1:{TestPort.Free()}/";
        using EmbedIO.WebServer server = new EmbedIO.WebServer(o => o.WithUrlPrefix(url).WithMode(EmbedIO.HttpListenerMode.EmbedIO))
            .WithWebApi("/api", m => m.WithController(() => new Server.Controllers.SequenceController()));
        _ = server.RunAsync(stop.Token);
        await RigApi.Until(() => server.State == EmbedIO.WebServerState.Listening);

        using HttpResponseMessage refused = await api.Http.PostAsync(url + "api/sequence/start", null);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        JsonNode answer = JsonNode.Parse(await refused.Content.ReadAsStringAsync())!;
        Assert.Equal((false, "Cannot start the sequence while an autofocus is running"), ((bool)answer["Success"]!, (string)answer["Error"]!));
        Assert.Equal(0, starts);

        cleanedUp.SetResult(null);
        await api.Ended(id);
        Assert.Equal(HttpStatusCode.OK, (await api.Http.PostAsync(url + "api/sequence/start", null)).StatusCode);
        Assert.Equal(1, starts);
        stop.Cancel();
    }

    [Fact]
    public async Task An_autofocus_leaves_nothing_behind_if_its_window_cannot_be_opened()
    {
        typeof(Mediators).GetField(nameof(Mediators.WindowFactory))!.SetValue(Rig.Mediators,
            InterfaceFake.Create<IWindowServiceFactory>((_, _) => throw new InvalidOperationException("no window")));
        RigApi.AssertFailed(await api.RunJob("focuser/autofocus"), "focuser.failed", "no window");
        Assert.False(DataContainer.afRun);
        Assert.False(AutofocusStarter.IsActive);
        Assert.Null(Rig.Camera.CaptureBlock);
    }

    [Fact]
    public async Task An_autofocus_does_not_get_in_the_way_of_whoever_takes_pictures()
    {
        Rig.Camera.CaptureBlock = "a loop of snapshots";
        RigApi.AssertError(await api.Post("focuser/autofocus"), 409, "camera.busy", "Something else in NINA takes pictures");
        Rig.Camera.CaptureBlock = null;
        Rig.Camera.Info.IsExposing = true;
        AssertFixture("camera.busy", 409, await api.Post("focuser/autofocus"));
        RunSequence();
        RigApi.AssertError(await api.Post("focuser/autofocus"), 409, "camera.busy", "The camera is exposing");
        Rig.Camera.Info.IsExposing = false;
        RigApi.AssertSucceeded(await api.RunJob("focuser/autofocus"));
    }

    /// <summary>With a log that leaves warnings out nothing tells the end of a canceled run but the call that returns.</summary>
    [Fact]
    public async Task After_a_canceled_autofocus_the_next_one_can_start_at_once()
    {
        Rig.Autofocus.Run = async (_, token) =>
        {
            StartForeignAutofocus();
            await Task.Delay(-1, token);
            return null;
        };
        string id = await api.StartJob("focuser/autofocus");
        await RigApi.Until(async () => (bool?)(await api.State())["topics"]!["autofocus"]!["running"] == true);
        await api.Send("DELETE", $"jobs/{id}");
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
        await RigApi.Until(async () => (string?)(await api.State())["topics"]!["autofocus"]!["lastRun"]?["result"] == "canceled");
        Rig.Autofocus.Run = (_, _) => Task.FromResult<AutoFocusReport?>(new AutoFocusReport());
        RigApi.AssertSucceeded(await api.RunJob("focuser/autofocus"));
    }

    /// <summary>NINA returns the report of the attempt it has rejected if the next one fails.</summary>
    [Fact]
    public async Task A_report_without_a_success_is_no_success()
    {
        Rig.Autofocus.Run = (_, _) =>
        {
            StartForeignAutofocus();
            return Task.FromResult<AutoFocusReport?>(new AutoFocusReport());
        };
        RigApi.AssertFailed(await api.RunJob("focuser/autofocus"), "focuser.autofocusFailed");
        Rig.Autofocus.Run = (_, _) =>
        {
            StartForeignAutofocus();
            foreach (var consumer in Rig.Focuser.Consumers.ToArray()) consumer.UpdateEndAutoFocusRun(new AutoFocusInfo(4.75, 12003, "L", DateTime.Now));
            return Task.FromResult<AutoFocusReport?>(new AutoFocusReport());
        };
        RigApi.AssertSucceeded(await api.RunJob("focuser/autofocus"));
    }

    private static AutoFocusReport ReportAt(double position) => new() { CalculatedFocusPoint = new FocusPoint { Position = position } };

    private Task<(int? Position, string Failure, int Attempts, string FirstFailure)> MeasureOffset(CancellationToken token = default) =>
        Server.Controllers.FilterOffsetController.MeasureFilterFocusPositionAsync(new FilterInfo("Ha", 0, 1), token);

    private void ReportSuccess()
    {
        foreach (var consumer in Rig.Focuser.Consumers.ToArray()) consumer.UpdateEndAutoFocusRun(new AutoFocusInfo(4.75, 12003, "Ha", DateTime.Now));
    }

    /// <summary>NINA's own autofocus writes a report for the attempt it rejects, too, and then tries again.</summary>
    [Fact]
    public async Task The_filter_offsets_wait_for_the_last_attempt_of_an_autofocus()
    {
        using var mediators = new MediatorsScope(Rig.Mediators);
        Rig.FilterWheel.Info.SelectedFilter = new FilterInfo("Ha", 0, 1);
        var secondAttempt = new TaskCompletionSource<AutoFocusReport?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Rig.Autofocus.Run = (_, _) =>
        {
            StartForeignAutofocus();
            // What the report of the first attempt does
            DataContainer.afRun = false;
            return secondAttempt.Task;
        };
        var measuring = MeasureOffset();
        await RigApi.Until(async () => (string?)(await api.State())["topics"]!["autofocus"]!["run"]?["startedBy"] == "filterOffsets");
        await Task.Delay(1500);
        Assert.False(measuring.IsCompleted);
        ReportSuccess();
        secondAttempt.SetResult(ReportAt(12003.6));
        Assert.Equal((12004, null, 1, null), await measuring);
        Assert.False(AutofocusStarter.IsActive);
    }

    [Fact]
    public async Task The_filter_offsets_try_a_failed_autofocus_once_more_and_never_use_its_report()
    {
        using var mediators = new MediatorsScope(Rig.Mediators);
        Rig.FilterWheel.Info.SelectedFilter = new FilterInfo("Ha", 0, 1);
        int runs = 0;
        Rig.Autofocus.Run = (_, _) =>
        {
            StartForeignAutofocus();
            if (++runs == 2) ReportSuccess();
            return Task.FromResult<AutoFocusReport?>(ReportAt(runs == 1 ? 500 : 12003));
        };
        var (position, failure, attempts, firstFailure) = await MeasureOffset();
        Assert.Equal((12003, null, 2), (position, failure, attempts));
        Assert.NotNull(firstFailure);

        Rig.Autofocus.Run = (_, _) => Task.FromResult<AutoFocusReport?>(ReportAt(double.NaN));
        (position, failure, attempts, _) = await MeasureOffset();
        Assert.Equal((null, 2), (position, attempts));
        Assert.Contains("non-finite", failure);
    }

    [Fact]
    public async Task Stopping_the_filter_offsets_cancels_the_autofocus_and_waits_until_it_has_cleaned_up()
    {
        using var mediators = new MediatorsScope(Rig.Mediators);
        using var stop = new CancellationTokenSource();
        var cleanedUp = new TaskCompletionSource<AutoFocusReport?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken seen = default;
        Rig.Autofocus.Run = (_, token) => { seen = token; return cleanedUp.Task; };
        var measuring = MeasureOffset(stop.Token);
        await RigApi.Until(() => AutofocusStarter.IsActive && seen.CanBeCanceled);
        stop.Cancel();
        Assert.True(seen.IsCancellationRequested);
        await Task.Delay(200);
        Assert.False(measuring.IsCompleted);
        cleanedUp.SetResult(null);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => measuring);
        Assert.Null(Rig.Camera.CaptureBlock);
    }

    [Fact]
    public async Task The_shutdown_cancels_an_autofocus_of_v3_also_without_the_ninaAPI()
    {
        var moving = new Moving<AutoFocusReport?>(null);
        Rig.Autofocus.Run = (_, token) => moving.Run(null, token);
        string id = await api.StartJob("focuser/autofocus");
        await RigApi.Until(() => moving.Targets.Count == 1);
        await Server.Controllers.AutofocusController.CancelAutofocusAsync();
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
        await RigApi.Until(() => !AutofocusStarter.IsActive);
    }

    [Fact]
    public async Task An_autofocus_fails_or_is_canceled_over_v3_and_over_the_old_way()
    {
        Rig.Autofocus.Run = (_, _) => Task.FromResult<AutoFocusReport?>(null);
        AssertFixture("focuser.autofocusFailed", await api.RunJob("focuser/autofocus"));
        Rig.Autofocus.Run = (_, _) => throw new InvalidOperationException("driver gone");
        AssertFixture("focuser.failed", await api.RunJob("focuser/autofocus"));
        Assert.False(DataContainer.afRun);

        foreach (bool old in new[] { false, true })
        {
            var moving = new Moving<AutoFocusReport?>(null);
            Rig.Autofocus.Run = (filter, token) => moving.Run(null, token);
            string id = await api.StartJob("focuser/autofocus");
            await RigApi.Until(() => moving.Targets.Count == 1);
            if (old) Assert.True(AutofocusStarter.CancelCurrent());
            else await api.Send("DELETE", $"jobs/{id}");
            Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
            Assert.Equal(1, moving.Canceled);
        }
        // Nothing runs any more
        await RigApi.Until(() => !AutofocusStarter.CancelCurrent());
    }

    [Fact]
    public async Task An_autofocus_needs_the_camera()
    {
        Rig.Camera.Use(false);
        RigApi.AssertError(await api.Post("focuser/autofocus"), 409, "camera.notConnected");
    }

    [Fact]
    public async Task An_autofocus_somebody_else_has_started_keeps_the_focuser()
    {
        StartForeignAutofocus();
        RigApi.AssertError(await api.Post("focuser/autofocus"), 409, "focuser.busy", "An autofocus is running");
    }

    [Fact]
    public async Task Driver_settings_are_read_and_written_by_name()
    {
        var driver = new SettingsDriver();
        Rig.Focuser.Driver = driver;
        JsonNode settings = (await api.Send("GET", "focuser/settings")).Body;
        // Neither what cannot be read nor what is not on the list
        Assert.Equal(["StepSize", "IsStalled", "MotorSpeeds", "BeepOnMove", "HeatingTemperature"], settings.AsObject().Select(field => field.Key));

        Assert.Equal(200, (await Set("HeatingTemperature", 25)).Status);
        Assert.Equal(200, (await Set("BeepOnMove", false)).Status);
        Assert.Equal((25, false), (driver.HeatingTemperature, driver.BeepOnMove));
        AssertFixture("focuser.noSuchSetting", 404, await Set("Position", 5));
        RigApi.AssertError(await Set("StepSize", 5), 404, "focuser.noSuchSetting");
        RigApi.AssertError(await Set("Heating", true), 501, "focuser.notSupported");
        RigApi.AssertError(await Set("BeepOnMove", 5), 400, "request.invalid");
        AssertFixture("focuser.failed", 500, await Set("MotorSpeed", "Fast"));
        Assert.Equal(1, driver.Position);

        Rig.Rotator.Driver = driver;
        Assert.Equal("""{"Backlash":1.5}""", (await api.Send("GET", "rotator/settings")).Body.ToJsonString());
        Assert.Equal(200, (await api.Put("rotator/settings", new() { ["name"] = "Backlash", ["value"] = 2.5 })).Status);
        Assert.Equal(2.5f, driver.Backlash);

        Task<(int Status, JsonNode Body)> Set(string name, JsonNode value) => api.Put("focuser/settings", new() { ["name"] = name, ["value"] = value });
    }

    [Fact]
    public async Task What_a_driver_does_not_have_is_not_supported_and_a_move_is_not_disturbed()
    {
        Rig.Focuser.Driver = Rig.Rotator.Driver = Rig.FilterWheel.Driver = new FakeDriver("Simulator");
        foreach (string path in new[] { "focuser/clear-stall", "focuser/reset-position", "rotator/reset-position", "filterwheel/calibrate" })
        {
            RigApi.AssertError(await api.Post(path), 501, $"{path.Split('/')[0]}.notSupported");
        }
        Assert.Equal("{}", (await api.Send("GET", "focuser/settings")).Body.ToJsonString());

        var driver = new SettingsDriver();
        Rig.Focuser.Driver = driver;
        var moving = new Moving<int>(-1);
        Rig.Focuser.Command = (method, args) => method.Name == "MoveFocuser" ? moving.Run(args![0], args[1]) : null;
        await api.StartJob("focuser/move", new() { ["position"] = 100 });
        RigApi.AssertError(await api.Post("focuser/reset-position"), 409, "focuser.busy");
        Assert.Equal(0, driver.Calls);
        Assert.Equal(200, (await api.Post("focuser/clear-stall")).Status);
        Assert.Equal(1, driver.Calls);
    }

#if PINS
    [Fact]
    public async Task Reverse_and_the_last_step_are_set_over_PINS()
    {
        var calls = new List<string>();
        Rig.Focuser.Command = (method, args) =>
        {
            if (method.Name.StartsWith("Set")) calls.Add($"{method.Name} {args![0]}");
            return null;
        };
        Assert.Equal(200, (await api.Put("focuser/reverse", new() { ["enabled"] = false })).Status);
        Assert.Equal(200, (await api.Put("focuser/max-step", new() { ["maxStep"] = 5000 })).Status);
        Assert.Equal(["SetReverse False", "SetMaxStep 5000"], calls);
        Rig.Focuser.Info = new FocuserInfo { Connected = true };
        RigApi.AssertError(await api.Put("focuser/reverse", new() { ["enabled"] = false }), 501, "focuser.notSupported");
        RigApi.AssertError(await api.Put("focuser/max-step", new() { ["maxStep"] = 5 }), 501, "focuser.notSupported");
        Assert.Equal(2, calls.Count);
    }
#endif

    // Rotator

    [Theory]
    [InlineData("rotator/move", "Move")]
    [InlineData("rotator/move-mechanical", "MoveMechanical")]
    public async Task The_rotator_turns_and_reports_where_it_got_to(string path, string call)
    {
        var calls = new List<string>();
        Rig.Rotator.Command = (method, args) =>
        {
            if (method.IsSpecialName) return null;
            calls.Add(FormattableString.Invariant($"{method.Name} {args![0]}"));
            return Task.FromResult(90.4567f);
        };
        RigApi.AssertSucceeded(await api.RunJob(path, new() { ["position"] = 90.5 }), """{"position":90.457}""");
        Assert.Equal([$"{call} 90.5"], calls);
    }

    [Fact]
    public async Task A_position_on_the_sky_needs_a_synchronized_rotator()
    {
        Rig.Rotator.Info.Synced = false;
        AssertFixture("rotator.notSynced", 409, await api.Post("rotator/move", new() { ["position"] = 5 }));
        Assert.Equal(202, (await api.Post("rotator/move-mechanical", new() { ["position"] = 5 })).Status);
    }

    [Fact]
    public async Task The_kinds_of_moves_replace_each_other_and_stop_ends_them()
    {
        var moving = new Moving<float>(float.NaN);
        Rig.Rotator.Command = (method, args) => method.Name.StartsWith("Move") ? moving.Run(args![0], args[1]) : null;
        string first = await api.StartJob("rotator/move", new() { ["position"] = 10 });
        await RigApi.Until(() => moving.Targets.Count == 1);
        moving.End = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string second = await api.StartJob("rotator/move-mechanical", new() { ["position"] = 20 });
        Assert.Equal("canceled", (string?)(await api.Ended(first))["state"]);
        await RigApi.Until(() => moving.Targets.Count == 2);
        // Whatever moves it
        api.BusyReason = "The end-of-night shutdown is running";
        Assert.Equal(200, (await api.Post("rotator/stop")).Status);
        Assert.Equal("canceled", (string?)(await api.Ended(second))["state"]);
        Assert.Single(Rig.Rotator.Connection.HaltCommand.Presses);
        Assert.Equal(["Halt"], Rig.RotatorDriver.Calls);

        Rig.RotatorDriver.WhenStopped = () => throw new InvalidOperationException("driver gone");
        RigApi.AssertError(await api.Post("rotator/stop"), 500, "rotator.failed", "driver gone");
        Assert.Equal(2, Rig.Rotator.Connection.HaltCommand.Presses.Count);
    }

    [Fact]
    public async Task A_rotator_somebody_else_moves_is_left_alone()
    {
        Rig.Rotator.Driver = InterfaceFake.Create<IRotator>((method, _) => method.Name == "get_IsMoving" ? true : null);
        List<string> commands = Record("rotator");
        AssertFixture("rotator.busy", await api.RunJob("rotator/move", new() { ["position"] = 5 }));
        Assert.DoesNotContain("Move", commands);
    }

    [Fact]
    public async Task A_new_target_waits_until_the_rotator_stands()
    {
        int looks = 0;
        Rig.Rotator.Driver = InterfaceFake.Create<IRotator>((method, _) => method.Name == "get_IsMoving" ? Interlocked.Increment(ref looks) < 4 : null);
        List<string> commands = Record("rotator");
        await api.RunJob("rotator/move", new() { ["position"] = 5 });
        Assert.Contains("Move", commands);
        Assert.Equal(4, looks);
    }

    [Fact]
    public async Task The_direction_of_the_rotator_is_set_not_switched_over()
    {
        foreach (bool enabled in new[] { true, true, false })
        {
            Assert.Equal(200, (await api.Put("rotator/reverse", new() { ["enabled"] = enabled })).Status);
            Assert.Equal((enabled, enabled), (Rig.RotatorDriver.Reverse, Rig.RotatorReverseInProfile));
        }
        Rig.RotatorDriver.ReverseFails = true;
        RigApi.AssertError(await api.Put("rotator/reverse", new() { ["enabled"] = true }), 500, "rotator.failed");
        Assert.False(Rig.RotatorReverseInProfile);
        Rig.Rotator.Info = new RotatorInfo { Connected = true };
        RigApi.AssertError(await api.Put("rotator/reverse", new() { ["enabled"] = true }), 501, "rotator.notSupported");
    }

    // For all of them

    [Fact]
    public async Task The_same_request_moves_once_and_another_body_is_refused()
    {
        var moving = new Moving<int>(-1);
        Rig.Focuser.Command = (method, args) => method.Name == "MoveFocuser" ? moving.Run(args![0], args[1]) : null;
        string first = await api.StartJob("focuser/move", new() { ["requestId"] = "same", ["position"] = 100 });
        Assert.Equal(first, await api.StartJob("focuser/move", new() { ["requestId"] = "same", ["position"] = 100 }));
        RigApi.AssertError(await api.Post("focuser/move", new() { ["requestId"] = "same", ["position"] = 200 }), 400, "request.invalid");
        moving.End.SetResult(100);
        RigApi.AssertSucceeded(await api.Ended(first), """{"position":100}""");
        Assert.Single(moving.Targets);
        Assert.Equal(0, moving.Canceled);
    }

    /// <summary>The app is closed: nobody listens, and a new start of the app reads the state.</summary>
    [Fact]
    public async Task A_result_waits_for_the_app()
    {
        Rig.Focuser.Command = (method, _) => method.Name == "MoveFocuser" ? Task.FromResult(100) : null;
        string id = await api.StartJob("focuser/move", new() { ["position"] = 100 });
        JsonNode? job = null;
        await RigApi.Until(async () => (string?)(job = (await api.State())["topics"]!["jobs"]!.AsArray().SingleOrDefault())?["state"] == "succeeded");
        Assert.Equal(id, (string?)job!["id"]);
        Assert.Equal("""{"position":100}""", job["result"]!.ToJsonString());
    }

    [Fact]
    public async Task A_job_of_before_the_restart_is_not_found()
    {
        AssertFixture("jobs.notFound", 404, await api.Send("GET", "jobs/000000000000-1"));
        AssertFixture("jobs.notFound", 404, await api.Send("DELETE", "jobs/000000000000-1"));
    }
}
