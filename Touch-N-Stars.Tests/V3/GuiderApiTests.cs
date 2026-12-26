using System.Text.Json.Nodes;
using NINA.Equipment.Interfaces;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>Starting and stopping the guider, its graph, its history and the events.</summary>
[Collection(HostCollection.Name)]
public class GuiderApiTests : IAsyncLifetime
{
    private RigApi api = null!;
    private readonly List<string> calls = new();
    private FakeRig Rig => api.Rig;

    /// <summary>Whether the guider guides, once it does.</summary>
    private TaskCompletionSource<bool>? starting;
    private Func<Task<bool>>? stopping;
    private bool settles;

    public async Task InitializeAsync()
    {
        api = await RigApi.StartAsync();
        // The guider is the last one the recorder joins
        await RigApi.Until(async () => (await api.Send("GET", "application/events")).Body["events"]!.AsArray().Any(e => (string?)e!["Event"] == "GUIDER-STATE"));
        Rig.GuiderDevice!.Become("Stopped");
        Rig.Guider.Command = (method, args) =>
        {
            switch (method.Name)
            {
                case "StartGuiding":
                    lock (calls) calls.Add($"start {args![0]}");
                    return Start((CancellationToken)args![2]!);
                case "StopGuiding":
                    lock (calls) calls.Add("stop");
                    return stopping?.Invoke() ?? Stop();
                default: return null;
            }
        };
    }

    public async Task DisposeAsync() => await api.DisposeAsync();

    private async Task<bool> Start(CancellationToken token)
    {
        if (starting != null)
        {
            Rig.GuiderDevice!.Become("Calibrating");
            // Like PHD2 in NINA: only the waiting ends
            try
            {
                if (!await starting.Task.WaitAsync(token)) return false;
            }
            catch (OperationCanceledException) when (settles)
            {
                // PHD2 guides already, and NINA only stops waiting for it to settle
            }
        }
        Rig.GuiderDevice!.Become("Guiding");
        return true;
    }

    private Task<bool> Stop()
    {
        bool ran = Rig.GuiderDevice!.Guider.State != "Stopped";
        Rig.GuiderDevice!.Become("Stopped");
        return Task.FromResult(ran);
    }

    private static JsonObject Calibrate(bool yes) => new() { ["calibrate"] = yes };

    public static IEnumerable<object[]> Fixtures => ContractCommands.Of("guider").Concat(ContractCommands.Of("application"));

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task The_commands_match_the_fixtures(string name)
    {
        Rig.Guide(0.5, -0.25, 100, 50);
        await ContractCommands.AssertAnswer(api, name, answer =>
        {
            const string time = "2026-12-25T21:30:00Z";
            foreach (JsonNode? entry in (answer["Steps"] ?? answer["events"])?.AsArray() ?? []) entry!["Time"] = time;
            if (answer["startedAt"] == null) return;
            Assert.Matches(@"^\d+\.\d+", (string)answer["version"]!);
            answer["startedAt"] = time;
            answer["time"] = time;
            answer["version"] = "3.3.0.1075";
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Starting_is_a_job_until_it_guides(bool calibrate)
    {
        starting = new TaskCompletionSource<bool>();
        string id = await api.StartJob("guider/start", Calibrate(calibrate));
        await RigApi.Until(() => Rig.GuiderDevice!.Guider.State == "Calibrating");
        RigApi.AssertError(await api.Post("guider/start", Calibrate(false)), 409, "guider.busy");
        Assert.Equal("running", (string?)(await api.Job(id))["state"]);
        starting.SetResult(true);
        RigApi.AssertSucceeded(await api.Ended(id));
        Assert.Equal([$"start {calibrate}"], calls);
    }

    [Fact]
    public async Task A_calibration_somebody_else_has_started_is_not_disturbed()
    {
        Rig.GuiderDevice!.Become("Calibrating");
        ContractCommands.AssertError(await api.Post("guider/start", Calibrate(false)), 409, "guider.busy");
        Assert.Empty(calls);
    }

    [Fact]
    public async Task PHD2_would_not_calibrate_while_it_guides()
    {
        Rig.GuiderDevice!.Become("Guiding");
        ContractCommands.AssertError(await api.Post("guider/start", Calibrate(true)), 409, "guider.isGuiding");
        RigApi.AssertSucceeded(await api.RunJob("guider/start", Calibrate(false)));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"calibrate":"yes"}""")]
    public async Task Whether_to_calibrate_has_to_be_said(string body) =>
        RigApi.AssertError(await api.Post("guider/start", JsonNode.Parse(body)!.AsObject()), 400, "request.invalid");

    [Fact]
    public async Task Without_a_guider_nothing_is_sent()
    {
        api.BusyReason = "The end-of-night shutdown is running";
        RigApi.AssertError(await api.Post("guider/start", Calibrate(false)), 409, "guider.busy", api.BusyReason);
        // Stopping always works
        Assert.Equal(200, (await api.Post("guider/stop")).Status);
        Rig.Guider.Use(false);
        calls.Clear();
        RigApi.AssertError(await api.Post("guider/start", Calibrate(false)), 409, "guider.notConnected");
        RigApi.AssertError(await api.Post("guider/stop"), 409, "guider.notConnected");
        Assert.Empty(calls);
    }

    [Fact]
    public async Task The_reason_comes_from_the_log()
    {
        starting = new TaskCompletionSource<bool>();
        string id = await api.StartJob("guider/start", Calibrate(false));
        await RigApi.Until(() => calls.Count == 1);
        api.Log.Write("ERROR", "PHD2Guider.cs", "Failed to start guiding. No star found");
        starting.SetResult(false);
        JsonNode job = await api.Ended(id);
        RigApi.AssertFailed(job, "guider.startFailed");
        ContractFixtures.AssertMatches("errors/guider.startFailed.json", job["error"]!.ToJsonString());

        starting = new TaskCompletionSource<bool>();
        starting.SetException(new InvalidOperationException("socket closed"));
        Rig.GuiderDevice!.Become("Stopped");
        RigApi.AssertFailed(await api.RunJob("guider/start", Calibrate(false)), "guider.failed", "socket closed");
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("delete")]
    public async Task A_calibration_is_stopped_for_real(string way)
    {
        starting = new TaskCompletionSource<bool>();
        string id = await api.StartJob("guider/start", Calibrate(true));
        await RigApi.Until(() => Rig.GuiderDevice!.Guider.State == "Calibrating");
        if (way == "stop") Assert.Equal((200, "{}"), Text(await api.Post("guider/stop")));
        else await api.Send("DELETE", $"jobs/{id}");
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
        Assert.Contains("stop", calls);
        Assert.Equal("Stopped", Rig.GuiderDevice!.Guider.State);
        // At once again
        starting = null;
        RigApi.AssertSucceeded(await api.RunJob("guider/start", Calibrate(true)));
    }

    [Fact]
    public async Task A_start_NINA_calls_a_success_although_it_was_canceled_is_stopped()
    {
        settles = true;
        starting = new TaskCompletionSource<bool>();
        string id = await api.StartJob("guider/start", Calibrate(false));
        await RigApi.Until(() => calls.Count == 1);
        await api.Send("DELETE", $"jobs/{id}");
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
        Assert.Equal("Stopped", Rig.GuiderDevice!.Guider.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_canceled_start_that_goes_on_guiding_is_a_failure(bool throws)
    {
        settles = true;
        starting = new TaskCompletionSource<bool>();
        stopping = () => throws ? throw new InvalidOperationException("socket closed") : Task.FromResult(false);
        string id = await api.StartJob("guider/start", Calibrate(false));
        await RigApi.Until(() => calls.Count == 1);
        await api.Send("DELETE", $"jobs/{id}");
        RigApi.AssertFailed(await api.Ended(id), "guider.notStopped", throws ? "socket closed" : "The guider does not stop, its state is Guiding");
    }

    /// <summary>The first attempt does nothing, the second one takes longer than usual. Either may be that of the canceled start.</summary>
    [Fact]
    public async Task A_stop_waits_for_the_end_of_the_start()
    {
        starting = new TaskCompletionSource<bool>();
        int stops = 0;
        stopping = async () =>
        {
            if (Interlocked.Increment(ref stops) == 1) return false;
            await Task.Delay(4000);
            return await Stop();
        };
        string id = await api.StartJob("guider/start", Calibrate(true));
        await RigApi.Until(() => calls.Count == 1);
        Assert.Equal((200, "{}"), Text(await api.Post("guider/stop")));
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
        Assert.Equal("Stopped", Rig.GuiderDevice!.Guider.State);
    }

    private static (int, string) Text((int Status, JsonNode Body) answer) => (answer.Status, answer.Body.ToJsonString());

    [Fact]
    public async Task The_program_of_the_guider_was_closed_during_the_start()
    {
        starting = new TaskCompletionSource<bool>();
        string id = await api.StartJob("guider/start", Calibrate(false));
        await RigApi.Until(() => calls.Count == 1);
        Rig.Guider.Use(false);
        RigApi.AssertFailed(await api.Ended(id), "guider.notConnected");
    }

    [Fact]
    public async Task Stopping_a_stopped_guider_works_and_one_that_goes_on_is_told()
    {
        Assert.Equal(200, (await api.Post("guider/stop")).Status);
        Rig.GuiderDevice!.Become("Guiding");
        stopping = () => Task.FromResult(false);
        ContractCommands.AssertError(await api.Post("guider/stop"), 500, "guider.notStopped");
        stopping = () => throw new InvalidOperationException("socket closed");
        RigApi.AssertError(await api.Post("guider/stop"), 500, "guider.failed", "socket closed");
    }

    [Fact]
    public async Task The_shutdown_knows_and_stops_a_start()
    {
        starting = new TaskCompletionSource<bool>();
        string id = await api.StartJob("guider/start", Calibrate(true));
        await RigApi.Until(() => StoppableWork.GuidingStart.IsRunning && calls.Count == 1);
        StoppableWork.GuidingStart.Stop();
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
        Assert.Equal("Stopped", Rig.GuiderDevice!.Guider.State);
    }

    [Fact]
    public async Task The_graph_is_that_of_NINA()
    {
        JsonNode graph = (await api.Send("GET", "guider/graph")).Body;
        foreach (string field in new[] { "RMS", "Interval", "MaxY", "MinY", "MaxDurationY", "MinDurationY", "GuideSteps", "HistorySize", "PixelScale", "Scale" })
        {
            Assert.True(graph[field] != null, field);
        }
        Assert.Equal(200, (await api.Post("guider/clear-graph")).Status);
        Assert.Single(Rig.Guider.Connection.ClearGraphCommand.Presses);
    }

    [Fact]
    public async Task The_folders_of_the_plugins_are_listed()
    {
        (int status, JsonNode answer) = await api.Send("GET", "application/plugins");
        Assert.Equal(200, status);
        Assert.NotEmpty(answer["plugins"]!.AsArray().Select(plugin => (string)plugin!));
    }

    [Fact]
    public async Task The_history_goes_on_where_the_client_stopped()
    {
        for (int i = 1; i <= 3; i++) Rig.Guide(i, 0, 0, 0);
        JsonNode all = (await api.Send("GET", "guider/history")).Body;
        Assert.Equal((api.Session, 3, 50000, 2.0), ((string)all["session"]!, (int)all["Count"]!, (int)all["MaxSize"]!, (double)all["PixelScale"]!));
        Assert.Equal([1, 2, 3], all["Steps"]!.AsArray().Select(step => (int)step!["id"]!));
        JsonNode rest = (await api.Send("GET", "guider/history?after=2")).Body;
        Assert.Equal([3.0], rest["Steps"]!.AsArray().Select(step => (double)step!["RADistanceRaw"]!));
        Assert.Empty((await api.Send("GET", "guider/history?after=3")).Body["Steps"]!.AsArray());
        RigApi.AssertError(await api.Send("GET", "guider/history?after=x"), 400, "request.invalid");
        // It belongs to the night, not to the graph
        await api.Post("guider/clear-graph");
        Assert.Equal(3, (int)(await api.Send("GET", "guider/history")).Body["Count"]!);
    }

    [Fact]
    public async Task What_happens_is_written_down()
    {
        Rig.GuiderDevice!.Become("Guiding");
        Rig.Mount.Info.Slewing = Rig.Mount.Info.TrackingEnabled = false;
        Rig.Mount.Broadcast();
        Rig.Focuser.Consumers.ToList().ForEach(consumer => consumer.AutoFocusRunStarting());
        api.Log.Write("INFO", "ImageSolver.cs", "Platesolving with parameters: FocalLength: 500");
        api.Log.Write("INFO", "ImageSolver.cs", "Platesolve successful: Coordinates");
        api.Log.CatchUp();
        JsonArray events = (await api.Send("GET", "application/events")).Body["events"]!.AsArray();
        string[] names = events.Select(e => (string)e!["Event"]!).ToArray();
        Assert.Equal(["MOUNT-SLEW-STOP", "MOUNT-TRACKING-STOP", "AUTOFOCUS-STARTING", "PLATESOLVE-START", "PLATESOLVE-SUCCESS"], names[^5..]);
        Assert.Contains(events, e => (string)e!["Event"]! == "GUIDER-STATE" && (string?)e["State"] == "Guiding");
        Assert.Equal(Enumerable.Range(1, names.Length), events.Select(e => (int)e!["id"]!));
        Assert.Single((await api.Send("GET", $"application/events?after={names.Length - 1}")).Body["events"]!.AsArray());
    }
}
