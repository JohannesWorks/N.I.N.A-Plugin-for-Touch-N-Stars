using System.Text.Json.Nodes;
using NINA.Core.Model.Equipment;
using NINA.Equipment.Interfaces;
using NINA.Profile;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>A panel with the settings of the Wanderer cover.</summary>
internal sealed class SettingsPanel() : FakeDriver("Simulator")
{
    public int HeaterPower { get; set; } = 1;
    public double OpenPositionAngle { get; set; } = 180;
    public double ClosePositionAngle { get; set; } = 5;
    public double CurrentPositionAngle => 5;
}

/// <summary>Light and cover of the flat panel, the runs of the flat assistant and the trained settings.</summary>
[Collection(HostCollection.Name)]
public class FlatsApiTests : IAsyncLifetime
{
    private RigApi api = null!;
    private readonly List<string> calls = new();
    private FakeRig Rig => api.Rig;

    /// <summary>What the panel does when NINA tells it to; the default obeys at once.</summary>
    private Func<string, object?, CancellationToken, Task>? driver;

    public async Task InitializeAsync()
    {
        api = await RigApi.StartAsync();
        Rig.FlatDevice.Command = (method, args) =>
        {
            if (method.Name is not ("OpenCover" or "CloseCover" or "ToggleLight" or "SetBrightness")) return null;
            object? value = method.Name is "ToggleLight" or "SetBrightness" ? args![0] : null;
            lock (calls) calls.Add($"{method.Name} {value}".Trim());
            Task done = driver?.Invoke(method.Name, value, (CancellationToken)args![^1]!) ?? Obey(method.Name, value);
            return method.ReturnType == typeof(Task) ? done : Said(done);
        };

        static async Task<bool> Said(Task done)
        {
            await done;
            return true;
        }
    }

    public async Task DisposeAsync() => await api.DisposeAsync();

    private Task Obey(string name, object? value)
    {
        switch (name)
        {
            case "OpenCover": Rig.FlatDevice.Info.CoverState = CoverState.Open; break;
            case "CloseCover": Rig.FlatDevice.Info.CoverState = CoverState.Closed; break;
            case "ToggleLight": Rig.FlatDevice.Info.LightOn = (bool)value!; break;
            default: Rig.FlatDevice.Info.Brightness = (int)value!; break;
        }
        return Task.CompletedTask;
    }

    private static JsonObject Run(string mode = "AutoExposure") => new()
    {
        ["mode"] = mode,
        ["filters"] = new JsonArray(new JsonObject
        {
            ["filterId"] = 0, ["count"] = 10, ["binning"] = "1x1", ["gain"] = -1, ["offset"] = -1, ["histogramMean"] = 50, ["meanTolerance"] = 10,
            ["minExposure"] = 0.1, ["maxExposure"] = 10, ["brightness"] = 50
        })
    };

    public static IEnumerable<object[]> Fixtures => ContractCommands.Of("flatdevice").Concat(ContractCommands.Of("flats"));

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task The_commands_match_the_fixtures(string name)
    {
        Train();
        Rig.FlatDevice.Driver = new SettingsPanel();
        await ContractCommands.AssertAnswer(api, name);
    }

    // The panel

    [Fact]
    public async Task The_cover_opens_and_closes()
    {
        RigApi.AssertSucceeded(await api.RunJob("flatdevice/open"));
        Assert.Equal(CoverState.Open, Rig.FlatDevice.Info.CoverState);
        RigApi.AssertSucceeded(await api.RunJob("flatdevice/close"));
        Assert.Equal(["OpenCover", "CloseCover"], calls);
    }

    [Fact]
    public async Task Light_and_brightness_are_verified()
    {
        RigApi.AssertSucceeded(await api.RunJob("flatdevice/light", new() { ["enabled"] = false }, "PUT"));
        RigApi.AssertSucceeded(await api.RunJob("flatdevice/brightness", new() { ["brightness"] = 200 }, "PUT"), """{"brightness":200}""");
        Assert.Equal(["ToggleLight False", "SetBrightness 200"], calls);
    }

    [Fact]
    public async Task A_panel_that_rounds_says_what_it_has()
    {
        driver = (name, value, _) => Obey(name, (int)value! / 10 * 10);
        RigApi.AssertSucceeded(await api.RunJob("flatdevice/brightness", new() { ["brightness"] = 105 }, "PUT"), """{"brightness":100}""");
    }

    [Theory]
    [InlineData("open", "POST", "{}")]
    [InlineData("close", "POST", "{}")]
    [InlineData("light", "PUT", """{"enabled":true}""")]
    [InlineData("brightness", "PUT", """{"brightness":5}""")]
    public async Task Without_a_panel_nothing_is_sent(string command, string method, string body)
    {
        Rig.FlatDevice.Use(false);
        ContractCommands.AssertError(await api.Send(method, $"flatdevice/{command}", JsonNode.Parse(body)!.AsObject()), 409, "flatdevice.notConnected");
        Rig.FlatDevice.Use(true);
        api.BusyReason = "The end-of-night shutdown is running";
        ContractCommands.AssertError(await api.Send(method, $"flatdevice/{command}", JsonNode.Parse(body)!.AsObject()), 409, "flatdevice.busy");
        api.BusyReason = null;
        Rig.FlatDevice.Info.SupportsOnOff = Rig.FlatDevice.Info.SupportsOpenClose = false;
        RigApi.AssertError(await api.Send(method, $"flatdevice/{command}", JsonNode.Parse(body)!.AsObject()), 501, "flatdevice.notSupported");
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData("light", "{}")]
    [InlineData("light", """{"enabled":1}""")]
    [InlineData("brightness", "{}")]
    [InlineData("brightness", """{"brightness":-1}""")]
    [InlineData("brightness", """{"brightness":1.5}""")]
    [InlineData("brightness", """{"brightness":"NaN"}""")]
    public async Task A_wrong_value_is_refused(string command, string body)
    {
        RigApi.AssertError(await api.Put($"flatdevice/{command}", JsonNode.Parse(body)!.AsObject()), 400, "request.invalid");
        Assert.Empty(calls);
    }

    [Fact]
    public async Task A_brightness_NINA_would_quietly_change_is_refused()
    {
        Rig.FlatDevice.Info.MinBrightness = 10;
        ContractCommands.AssertError(await api.Put("flatdevice/brightness", new() { ["brightness"] = 256 }), 409, "flatdevice.outOfRange");
        RigApi.AssertError(await api.Put("flatdevice/brightness", new() { ["brightness"] = 9 }), 409, "flatdevice.outOfRange");
        Assert.Equal(202, (await api.Put("flatdevice/brightness", new() { ["brightness"] = 0 })).Status);
    }

    /// <summary>NINA returns without a word, whatever went wrong.</summary>
    [Fact]
    public async Task What_the_panel_did_not_do_is_a_failure()
    {
        Rig.FlatDevice.Info.CoverState = CoverState.Open;
        driver = (_, _, _) =>
        {
            Rig.FlatDevice.Info.CoverState = CoverState.NeitherOpenNorClosed;
            return Task.CompletedTask;
        };
        JsonNode[] jobs = await Task.WhenAll(api.RunJob("flatdevice/close"), api.RunJob("flatdevice/light", new() { ["enabled"] = false }, "PUT"));
        RigApi.AssertFailed(jobs[0], "flatdevice.notReached");
        ContractFixtures.AssertMatches("errors/flatdevice.notReached.json", jobs[0]["error"]!.ToJsonString());
        RigApi.AssertFailed(jobs[1], "flatdevice.notReached", "The light is still on");
        RigApi.AssertFailed(await api.RunJob("flatdevice/brightness", new() { ["brightness"] = 5 }, "PUT"), "flatdevice.notReached", "The brightness is still 80");
    }

    [Fact]
    public async Task What_the_driver_throws_reaches_the_client()
    {
        driver = (_, _, _) => throw new InvalidOperationException("serial port gone");
        RigApi.AssertFailed(await api.RunJob("flatdevice/close"), "flatdevice.failed", "serial port gone");
    }

    [Fact]
    public async Task A_lost_connection_ends_the_closing()
    {
        driver = (_, _, _) =>
        {
            Rig.FlatDevice.Use(false);
            return Task.CompletedTask;
        };
        RigApi.AssertFailed(await api.RunJob("flatdevice/close"), "flatdevice.notConnected");
    }

    private TaskCompletionSource Hang()
    {
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        driver = async (name, value, token) =>
        {
            await using CancellationTokenRegistration _ = token.Register(() => end.TrySetCanceled());
            try
            {
                await end.Task;
            }
            catch (OperationCanceledException)
            {
                // NINA swallows it
                return;
            }
            await Obey(name, value);
        };
        return end;
    }

    [Fact]
    public async Task Closing_replaces_an_opening_and_the_light_does_not_wait_for_it()
    {
        Hang();
        string opening = await api.StartJob("flatdevice/open");
        await RigApi.Until(() => calls.Count == 1);
        driver = null;
        RigApi.AssertSucceeded(await api.RunJob("flatdevice/light", new() { ["enabled"] = false }, "PUT"));
        Assert.Equal("running", (string?)(await api.Job(opening))["state"]);
        RigApi.AssertError(await api.Post("flatdevice/open"), 409, "flatdevice.busy");
        RigApi.AssertSucceeded(await api.RunJob("flatdevice/close"));
        Assert.Equal("canceled", (string?)(await api.Ended(opening))["state"]);
        Assert.Equal(CoverState.Closed, Rig.FlatDevice.Info.CoverState);
    }

    /// <summary>With the list of the plugin itself, in which the opening is.</summary>
    [Fact]
    public async Task An_opening_does_not_keep_its_own_panel_busy()
    {
        api.AsksPlugin = true;
        Hang();
        string opening = await api.StartJob("flatdevice/open");
        await RigApi.Until(() => calls.Count == 1);
        Assert.Contains("cover opening", ImagingActivity.BusyReason(RigDevices.FlatPanel));
        driver = null;
        RigApi.AssertSucceeded(await api.RunJob("flatdevice/light", new() { ["enabled"] = false }, "PUT"));
        RigApi.AssertSucceeded(await api.RunJob("flatdevice/brightness", new() { ["brightness"] = 5 }, "PUT"), """{"brightness":5}""");
        RigApi.AssertSucceeded(await api.RunJob("flatdevice/close"));
        Assert.Equal("canceled", (string?)(await api.Ended(opening))["state"]);
    }

    /// <summary>NINA's info still has the state of the last poll when the driver refuses at once.</summary>
    [Theory]
    [InlineData("close", CoverState.Closed, CoverState.Open)]
    [InlineData("open", CoverState.Open, CoverState.Closed)]
    public async Task Only_the_driver_knows_where_the_cover_is(string command, CoverState old, CoverState real)
    {
        Rig.FlatDevice.Info.CoverState = old;
        Rig.CoverOfDriver = () => real;
        driver = (_, _, _) => Task.CompletedTask;
        RigApi.AssertFailed(await api.RunJob($"flatdevice/{command}"), "flatdevice.notReached", $"The cover stopped at {real}");
    }

    [Fact]
    public async Task A_driver_that_does_not_answer_is_no_success_and_blocks_nobody()
    {
        using var release = new ManualResetEventSlim();
        int asked = 0;
        Rig.CoverOfDriver = () =>
        {
            Interlocked.Increment(ref asked);
            release.Wait();
            return CoverState.Closed;
        };
        try
        {
            string id = await api.StartJob("flatdevice/close");
            await RigApi.Until(() => Volatile.Read(ref asked) == 1);
            RigApi.AssertSucceeded(await api.RunJob("flatdevice/light", new() { ["enabled"] = false }, "PUT"));
            RigApi.AssertFailed(await api.Ended(id), "flatdevice.notReached", "The driver does not say where the cover is");
            string second = await api.StartJob("flatdevice/close");
            await RigApi.Until(() => calls.Count == 3);
            await api.Send("DELETE", $"jobs/{second}");
            Assert.Equal("canceled", (string?)(await api.Ended(second))["state"]);
            Assert.Equal(1, asked);
        }
        finally
        {
            release.Set();
        }
        Rig.CoverOfDriver = () => throw new InvalidOperationException("no answer");
        RigApi.AssertFailed(await api.RunJob("flatdevice/close"), "flatdevice.notReached", "The driver does not say where the cover is");
    }

    [Fact]
    public async Task An_opening_that_had_to_wait_does_not_begin_during_the_shutdown()
    {
        var end = new TaskCompletionSource();
        driver = (_, _, _) => end.Task; // does not react to being canceled
        string closing = await api.StartJob("flatdevice/close");
        await RigApi.Until(() => calls.Count == 1);
        string opening = await api.StartJob("flatdevice/open");
        api.BusyReason = "The end-of-night shutdown is running";
        end.SetResult();
        RigApi.AssertFailed(await api.Ended(opening), "flatdevice.busy", "The end-of-night shutdown is running");
        await api.Ended(closing);
        Assert.Equal(["CloseCover"], calls);
    }

    [Fact]
    public async Task A_canceled_closing_is_told_as_that()
    {
        Rig.FlatDevice.Info.CoverState = CoverState.Open;
        Hang();
        string id = await api.StartJob("flatdevice/close");
        await RigApi.Until(() => calls.Count == 1);
        Assert.Equal(200, (await api.Send("DELETE", $"jobs/{id}")).Status);
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
    }

    [Fact]
    public async Task The_last_brightness_wins()
    {
        TaskCompletionSource first = Hang();
        string id = await api.StartJob("flatdevice/brightness", new() { ["brightness"] = 10 }, "PUT");
        await RigApi.Until(() => calls.Count == 1);
        driver = null;
        RigApi.AssertSucceeded(await api.RunJob("flatdevice/brightness", new() { ["brightness"] = 20 }, "PUT"), """{"brightness":20}""");
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
        first.TrySetResult();
        Assert.Equal(20, Rig.FlatDevice.Info.Brightness);
    }

    [Theory]
    [InlineData("HeaterPower", "4", 400, "request.invalid")]
    [InlineData("OpenPositionAngle", "-1", 400, "request.invalid")]
    [InlineData("CurrentPositionAngle", "5", 404, "flatdevice.noSuchSetting")]
    [InlineData("MaxBrightness", "5", 404, "flatdevice.noSuchSetting")]
    public async Task Settings_that_cannot_be_are_refused(string name, string value, int status, string code)
    {
        Rig.FlatDevice.Driver = new SettingsPanel();
        RigApi.AssertError(await api.Put("flatdevice/settings", new() { ["name"] = name, ["value"] = JsonNode.Parse(value) }), status, code);
    }

    [Fact]
    public async Task The_shutdown_knows_and_stops_an_opening()
    {
        Hang();
        string id = await api.StartJob("flatdevice/open");
        await RigApi.Until(() => StoppableWork.CoverOpening.IsRunning);
        StoppableWork.CoverOpening.Stop();
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
        Assert.False(StoppableWork.CoverOpening.IsRunning);
    }

    // Runs

    [Fact]
    public async Task A_run_is_a_job_until_its_last_frame()
    {
        string id = await api.StartJob("flats/start", Run());
        await RigApi.Until(() => api.Flats.IsRunning);
        Assert.Equal(("AutoExposure", 10, 50.0), (api.Flats.Request!.Mode, api.Flats.Request.Filters[0].Count, api.Flats.Request.Filters[0].HistogramMean));
        foreach (string path in new[] { "flatdevice/open", "flatdevice/close", "filterwheel/change-filter", "focuser/autofocus" })
        {
            RigApi.AssertError(await api.Post(path, new() { ["filter"] = 1 }), 409, $"{path.Split('/')[0]}.busy");
        }
        RigApi.AssertError(await api.Put("flatdevice/light", new() { ["enabled"] = true }), 409, "flatdevice.busy");
        api.Flats.End(new FlatRunOutcome("3f0c", false, null, true, null));
        RigApi.AssertSucceeded(await api.Ended(id), """{"runId":"3f0c"}""");
    }

    [Fact]
    public async Task A_second_run_is_refused()
    {
        string id = await api.StartJob("flats/start", Run());
        await RigApi.Until(() => api.Flats.IsRunning);
        RigApi.AssertError(await api.Post("flats/start", Run()), 409, "flats.busy");
        api.Flats.End(new FlatRunOutcome("1", false, null, true, null));
        await api.Ended(id);
        // One of the old address has no job
        api.Flats.IsRunning = true;
        ContractCommands.AssertError(await api.Post("flats/start", Run()), 409, "flats.busy");
        api.Flats.IsRunning = false;
        api.Flats.Refusal = (503, "A sequence is running");
        RigApi.AssertError(await api.Post("flats/start", Run()), 409, "flats.busy", "A sequence is running");
        api.Flats.Refusal = (400, "No such filter");
        RigApi.AssertError(await api.Post("flats/start", Run()), 400, "request.invalid", "No such filter");
        api.Flats.Refusal = (200, null);
        api.BusyReason = "The end-of-night shutdown is running";
        RigApi.AssertError(await api.Post("flats/start", Run()), 409, "flats.busy", "The end-of-night shutdown is running");
        api.BusyReason = null;
        Rig.Camera.Use(false);
        RigApi.AssertError(await api.Post("flats/start", Run()), 409, "camera.notConnected");
    }

    [Fact]
    public async Task A_run_that_was_faster_is_told()
    {
        api.Flats.StartFails = "Another run is active";
        RigApi.AssertFailed(await api.RunJob("flats/start", Run()), "flats.busy", "Another run is active");
    }

    [Theory]
    [InlineData("post")]
    [InlineData("delete")]
    [InlineData("elsewhere")]
    public async Task Stopping_ends_the_run_and_the_job(string way)
    {
        api.Flats.StopsAtOnce = false;
        string id = await api.StartJob("flats/start", Run());
        await RigApi.Until(() => api.Flats.IsRunning);
        if (way == "post") Assert.Equal(200, (await api.Post("flats/stop")).Status);
        if (way == "delete") await api.Send("DELETE", $"jobs/{id}");
        if (way == "elsewhere") api.Flats.Stop();
        await RigApi.Until(() => api.Flats.Stops > 0);
        // The exposure is aborted and the light switched off first
        Assert.Equal("running", (string?)(await api.Job(id))["state"]);
        RigApi.AssertError(await api.Post("flats/start", Run()), 409, "flats.busy");
        api.Flats.End(new FlatRunOutcome("1", true, null, false, null));
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
    }

    [Fact]
    public async Task Stopping_also_ends_a_run_without_a_job()
    {
        api.Flats.IsRunning = true;
        Assert.Equal(200, (await api.Post("flats/stop")).Status);
        Assert.Equal(1, api.Flats.Stops);
        Assert.False(api.Flats.IsRunning);
    }

    [Theory]
    [InlineData(true, FlatWizardService.SequenceStarted, false, null, "flats.stoppedBySequence")]
    [InlineData(false, "The camera was disconnected", false, null, "flats.failed")]
    [InlineData(false, null, false, "Ha: too bright", "flats.incomplete")]
    public async Task A_run_that_did_not_work_fails(bool stopped, string? error, bool complete, string? problem, string code)
    {
        string id = await api.StartJob("flats/start", Run());
        await RigApi.Until(() => api.Flats.IsRunning);
        api.Flats.End(new FlatRunOutcome("1", stopped, error, complete, problem));
        JsonNode job = await api.Ended(id);
        RigApi.AssertFailed(job, code);
        ContractFixtures.AssertMatches($"errors/{code}.json", job["error"]!.ToJsonString());
    }

    [Theory]
    [InlineData("mode", "\"Unknown\"")]
    [InlineData("mode", "null")]
    [InlineData("darkCount", "-1")]
    [InlineData("filters", "[]")]
    [InlineData("filters", "[null]")]
    [InlineData("filters", "[{\"count\":0}]")]
    [InlineData("filters", "[{\"count\":1,\"histogramMean\":-1}]")]
    [InlineData("filters", "[{\"count\":1,\"minExposure\":\"NaN\"}]")]
    [InlineData("filters", "[{\"count\":1,\"minExposure\":5,\"maxExposure\":1}]")]
    public async Task A_run_that_can_never_work_is_refused(string field, string value)
    {
        JsonObject body = Run();
        body[field] = JsonNode.Parse(value);
        RigApi.AssertError(await api.Post("flats/start", body), 400, "request.invalid");
        Assert.Null(api.Flats.Request);
    }

    // Trained settings

    private void Train() => FakeRig.OutsideOfTheUI(() => Rig.Profile.ActiveProfile.FlatDeviceSettings.AddTrainedFlatExposureSetting(1, new BinningMode(2, 2), 100, 10, 80, 1.5));

    [Fact]
    public async Task Trained_settings_are_added_changed_and_removed()
    {
        Train();
        JsonNode added = (await api.Post("flats/add-trained-setting")).Body;
        Assert.Equal(1, (int)added["index"]!);
        var values = new JsonObject
        {
            ["index"] = 1, ["Filter"] = 0, ["Binning"] = new JsonObject { ["X"] = 1, ["Y"] = 1 }, ["Gain"] = 5, ["Offset"] = 6, ["Brightness"] = 7, ["Time"] = 0.5
        };
        Assert.Equal(200, (await api.Put("flats/trained-setting", values)).Status);
        JsonArray settings = (await api.Send("GET", "flats/trained-settings")).Body["settings"]!.AsArray();
        Assert.Equal((1, 100, 0, 5, 0.5), ((int)settings[0]!["Filter"]!, (int)settings[0]!["Gain"]!, (int)settings[1]!["Filter"]!, (int)settings[1]!["Gain"]!, (double)settings[1]!["Time"]!));
        Assert.Equal(200, (await api.Post("flats/remove-trained-setting", new() { ["index"] = 0 })).Status);
        Assert.Equal(5, Rig.Profile.ActiveProfile.FlatDeviceSettings.TrainedFlatExposureSettings.Single().Gain);
        ContractCommands.AssertError(await api.Post("flats/remove-trained-setting", new() { ["index"] = 1 }), 409, "flats.noSuchTrainedSetting");
        values.Remove("requestId");
        RigApi.AssertError(await api.Put("flats/trained-setting", values.DeepClone().AsObject()), 409, "flats.noSuchTrainedSetting");
        values.Remove("Gain");
        RigApi.AssertError(await api.Put("flats/trained-setting", values), 400, "request.invalid");
    }
}
