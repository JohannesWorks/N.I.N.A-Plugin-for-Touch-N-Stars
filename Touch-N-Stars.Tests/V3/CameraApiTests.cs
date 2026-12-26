using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using NINA.Core.Enum;
using NINA.Core.Model;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Model;
using NINA.Image.Interfaces;
using NINA.PlateSolving;
using NINA.WPF.Base.Interfaces.Mediator;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>A rig whose camera takes pictures, cools and can be set.</summary>
public abstract class CameraApiTest : IAsyncLifetime
{
    private protected RigApi Api = null!;
    private protected FakeExposure Exposure = null!;
    private protected FakeCameraDriver Driver = null!;
    private protected FakeRig Rig => Api.Rig;
    private protected FakeCamera Camera => Rig.Camera;

    /// <summary>What NINA was told to do with the camera.</summary>
    private protected readonly List<string> Commands = new();

    public virtual async Task InitializeAsync()
    {
        Api = await RigApi.StartAsync();
        Driver = Prepare(Camera);
        Exposure = new FakeExposure(Camera);
        Rig.Imaging.Capture = Exposure.Run;
    }

    public virtual async Task DisposeAsync() => await Api.DisposeAsync();

    private protected FakeCameraDriver Prepare(FakeCamera camera)
    {
        var driver = new FakeCameraDriver();
        camera.Driver = driver.Camera;
        camera.Connection.Cam = driver.Camera;
        camera.Info.IsExposing = false;
        camera.TempChangeRunning = false;
        camera.Command = (method, args) => Do(camera, driver, method, args);
        return driver;
    }

    /// <summary>As the camera of NINA: what it refuses, it refuses without a word.</summary>
    private object? Do(FakeCamera camera, FakeCameraDriver driver, MethodInfo method, object?[]? args)
    {
        if (method.IsSpecialName) return null;
        lock (Commands) Commands.Add(method.Name);
        switch (method.Name)
        {
            case "SetBinning":
                driver["BinX"] = args![0];
                driver["BinY"] = args[1];
                break;
            case "SetDewHeater": camera.Info.DewHeaterOn = (bool)args![0]!; break;
            case "SetUSBLimit": camera.Info.USBLimit = (int)args![0]!; break;
            case "SetReadoutMode": camera.Info.ReadoutMode = (short)args![0]!; break;
            case "SetReadoutModeForNormalImages": camera.Info.ReadoutModeForNormalImages = (short)args![0]!; break;
            case "AbortExposure": camera.Info.IsExposing = false; break;
        }
        return null;
    }

    private protected static readonly JsonObject Short = new() { ["duration"] = 0.5 };
    private protected static JsonObject Body(string json) => JsonNode.Parse(json)!.AsObject();

    private protected static void AssertFixture(string code, int status, (int Status, JsonNode Body) answer)
    {
        Assert.True(status == answer.Status, answer.Body.ToJsonString());
        ContractFixtures.AssertMatches($"errors/{code}.json", answer.Body.ToJsonString());
    }

    private protected static void AssertFixture(string code, JsonNode job)
    {
        Assert.Equal("failed", (string?)job["state"]);
        ContractFixtures.AssertMatches($"errors/{code}.json", job["error"]!.ToJsonString());
    }

    /// <summary>Sends the command of a fixture and compares the answer.</summary>
    private protected async Task SendFixture(string name)
    {
        JsonNode fixture = ContractFixtures.Read($"commands/{name}.json");
        string path = ((string)fixture["path"]!).Replace("b1f0c2d4e6a8", Api.Session).TrimStart('/');
        var request = new HttpRequestMessage(new HttpMethod((string)fixture["method"]!), path);
        if (fixture["body"] is { } body) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await Api.Http.SendAsync(request);
        string answer = (await response.Content.ReadAsStringAsync()).Replace(Api.Session, "b1f0c2d4e6a8");
        Assert.True((int)fixture["status"]! == (int)response.StatusCode, answer);
        Assert.True(JsonNode.DeepEquals(fixture["answer"], JsonNode.Parse(answer)), answer);
    }

    /// <summary>The jobs as the topic shows them, with the values that differ each time replaced by those of the fixture.</summary>
    private protected async Task AssertJobs(string fixture)
    {
        JsonNode expected = ContractFixtures.Read($"topics/{fixture}.json");
        string jobs = "";
        // The topic follows a moment after the job
        for (int i = 0; i < 100 && (i == 0 || !JsonNode.DeepEquals(expected, JsonNode.Parse(jobs))); i++)
        {
            await Task.Delay(20);
            jobs = await ReadJobs();
        }
        ContractFixtures.AssertMatches($"topics/{fixture}.json", jobs);
    }

    private async Task<string> ReadJobs()
    {
        JsonArray jobs = (await Api.State())["topics"]!["jobs"]!.AsArray();
        foreach (JsonNode? job in jobs)
        {
            job!["startedAt"] = "2026-12-25T21:30:00Z";
            if (job["endedAt"] != null) job["endedAt"] = "2026-12-25T21:30:30Z";
            if (job["progress"]?["exposureEndsAt"] != null) job["progress"]!["exposureEndsAt"] = "2026-12-25T21:30:05Z";
        }
        return jobs.ToJsonString().Replace(Api.Session, "b1f0c2d4e6a8");
    }

    private protected async Task<JsonNode> WaitForStep(string id, string step)
    {
        JsonNode job = null!;
        await RigApi.Until(async () => (string?)(job = await Api.Job(id))["progress"]?["step"] == step || (string?)job["state"] != "running");
        Assert.True((string?)job["progress"]?["step"] == step, job.ToJsonString());
        return job;
    }

    /// <summary>NINA's queue: writes the file a moment later, or not.</summary>
    private protected void SaveImages(string? failure = null, int errorNumber = 0, string path = "C:/images/2026-12-25_22-25-14_Ha_300.00s_0002.fits")
    {
        Rig.Images.Enqueue = (data, prepared) =>
        {
            _ = Task.Run(async () =>
            {
                await prepared;
                if (failure != null)
                {
                    await Rig.Images.Fail(new ImageSaveFailedEventArgs(data, "", "", ImageSaveFailureStage.SaveToDisk, new IOException(failure, errorNumber)));
                    return;
                }
                Rig.Images.Save(new ImageSavedEventArgs { MetaData = data.MetaData, PathToImage = new Uri(path), IsBayered = false });
            });
            return Task.CompletedTask;
        };
    }
}

[Collection(HostCollection.Name)]
public sealed class CameraSettingsApiTests : CameraApiTest
{
    [Theory]
    [InlineData("camera.cool")]
    [InlineData("camera.warm")]
    [InlineData("camera.stopTemperatureChange")]
    [InlineData("camera.dewHeater")]
    [InlineData("camera.binning")]
    [InlineData("camera.usbLimit")]
    [InlineData("camera.readoutMode")]
    [InlineData("camera.readoutModeForImages")]
    [InlineData("camera.readoutModeForSnapshots")]
    [InlineData("camera.capture")]
    [InlineData("camera.abortExposure")]
    public Task The_commands_match_the_fixtures(string name) => SendFixture(name);

    public static IEnumerable<object[]> All =>
    [
        ["POST", "capture", """{"duration":1}"""], ["POST", "abort-exposure", "{}"], ["POST", "cool", """{"temperature":-10}"""], ["POST", "warm", "{}"],
        ["POST", "stop-temperature-change", "{}"], ["PUT", "dew-heater", """{"enabled":true}"""], ["PUT", "binning", """{"x":2,"y":2}"""],
        ["PUT", "usb-limit", """{"limit":50}"""], ["PUT", "readout-mode", """{"mode":1}"""], ["PUT", "readout-mode/images", """{"mode":1}"""],
        ["PUT", "readout-mode/snapshots", """{"mode":1}"""], ["GET", "settings", "{}"], ["PUT", "settings", """{"name":"FanSpeed","value":1}"""]
    ];

    [Theory]
    [MemberData(nameof(All))]
    public async Task Without_a_connection_a_command_is_refused_at_once(string method, string path, string body)
    {
        Camera.Use(false);
        RigApi.AssertError(await Api.Send(method, $"camera/{path}", Body(body)), 409, "camera.notConnected", "The device is not connected");
        Assert.Empty(Commands);
        Assert.Empty((await Api.State())["topics"]!["jobs"]!.AsArray());
    }

#if !PINS
    [Theory]
    [MemberData(nameof(All))]
    public async Task NINA_has_no_guide_camera(string method, string path, string body) =>
        AssertFixture("guidecamera.notAvailable", 501, await Api.Send(method, $"guidecamera/{path}", Body(body)));
#endif

    [Theory]
    [InlineData("POST", "focuser/capture")]
    [InlineData("PUT", "mount/dew-heater")]
    [InlineData("GET", "weather/settings")]
    public async Task Other_devices_do_not_have_them(string method, string path) =>
        RigApi.AssertError(await Api.Send(method, path, Body("""{"duration":1,"enabled":true}""")), 404, "request.unknownAddress");

    [Theory]
    [InlineData("POST", "capture", "{}")]
    [InlineData("POST", "capture", """{"duration":-1}""")]
    [InlineData("POST", "capture", """{"duration":"NaN"}""")]
    [InlineData("POST", "capture", """{"duration":86401}""")]
    [InlineData("POST", "capture", """{"duration":1,"gain":-1}""")]
    [InlineData("POST", "capture", """{"duration":1,"gain":1.5}""")]
    [InlineData("POST", "capture", """{"duration":1,"save":"yes"}""")]
    [InlineData("POST", "capture", """{"duration":1,"targetName":""}""")]
    [InlineData("POST", "abort-exposure", """{"others":1}""")]
    [InlineData("POST", "cool", "{}")]
    [InlineData("POST", "cool", """{"temperature":"NaN"}""")]
    [InlineData("POST", "cool", """{"temperature":-101}""")]
    [InlineData("POST", "cool", """{"temperature":-10,"minutes":-1}""")]
    [InlineData("POST", "warm", """{"minutes":"Infinity"}""")]
    [InlineData("PUT", "dew-heater", "{}")]
    [InlineData("PUT", "binning", """{"x":2}""")]
    [InlineData("PUT", "binning", """{"x":0,"y":1}""")]
    [InlineData("PUT", "usb-limit", "{}")]
    [InlineData("PUT", "usb-limit", """{"limit":-1}""")]
    [InlineData("PUT", "readout-mode", "{}")]
    [InlineData("PUT", "readout-mode/images", """{"mode":-1}""")]
    public async Task A_value_that_is_missing_or_never_possible_is_refused(string method, string path, string body)
    {
        RigApi.AssertError(await Api.Send(method, $"camera/{path}", Body(body)), 400, "request.invalid");
        Assert.Empty(Commands);
        Assert.Empty(Exposure.Started);
    }

    [Fact]
    public async Task What_NINA_would_ignore_is_an_error()
    {
        AssertFixture("camera.outOfRange", 409, await Api.Put("camera/binning", Body("""{"x":2,"y":1}""")));
        RigApi.AssertError(await Api.Put("camera/usb-limit", Body("""{"limit":34}""")), 409, "camera.outOfRange", "The USB limit is from 35 to 100");
        RigApi.AssertError(await Api.Put("camera/usb-limit", Body("""{"limit":101}""")), 409, "camera.outOfRange");
        foreach (string path in new[] { "readout-mode", "readout-mode/images", "readout-mode/snapshots" })
        {
            RigApi.AssertError(await Api.Put($"camera/{path}", Body("""{"mode":2}""")), 409, "camera.outOfRange", "The camera has 2 readout modes");
        }
        Camera.Info.HasDewHeater = Camera.Info.CanSetUSBLimit = Camera.Info.CanSetTemperature = Camera.Info.CanSetGain = false;
        RigApi.AssertError(await Api.Put("camera/dew-heater", Body("""{"enabled":true}""")), 501, "camera.notSupported");
        RigApi.AssertError(await Api.Put("camera/usb-limit", Body("""{"limit":50}""")), 501, "camera.notSupported");
        RigApi.AssertError(await Api.Post("camera/cool", Body("""{"temperature":-10}""")), 501, "camera.notSupported");
        RigApi.AssertError(await Api.Post("camera/warm"), 501, "camera.notSupported");
        RigApi.AssertError(await Api.Post("camera/capture", Body("""{"duration":1,"gain":5}""")), 501, "camera.notSupported");
        Assert.Empty(Commands);
    }

    [Fact]
    public async Task Settings_reach_the_camera()
    {
        Assert.Equal(200, (await Api.Put("camera/dew-heater", Body("""{"enabled":false}"""))).Status);
        Assert.Equal(200, (await Api.Put("camera/usb-limit", Body("""{"limit":35}"""))).Status);
        Assert.Equal(200, (await Api.Put("camera/binning", Body("""{"x":2,"y":2}"""))).Status);
        Assert.Equal(200, (await Api.Put("camera/readout-mode", Body("""{"mode":0}"""))).Status);
        Assert.Equal(200, (await Api.Put("camera/readout-mode/images", Body("""{"mode":1}"""))).Status);
        Assert.Equal(200, (await Api.Put("camera/readout-mode/snapshots", Body("""{"mode":0}"""))).Status);
        CameraInfo info = Camera.Info;
        Assert.Equal((false, 35, 2, 2), (info.DewHeaterOn, info.USBLimit, info.BinX, info.BinY));
        Assert.Equal((0, 1, 0), (info.ReadoutMode, info.ReadoutModeForNormalImages, info.ReadoutModeForSnapImages));
        // Through the camera that also writes the profile
        Assert.Equal((short)0, Driver["ReadoutModeForSnapImages"]);
    }

    /// <summary>INDI: NINA reads the binning back before the driver has it, and never again.</summary>
    [Fact]
    public async Task A_binning_that_the_driver_takes_later_is_shown()
    {
        Camera.Command = (method, _) =>
        {
            if (method.Name == "SetBinning")
            {
                Camera.Info.BinX = 1;
                Task.Delay(300).ContinueWith(_ =>
                {
                    Driver["BinX"] = (short)2;
                    Driver["BinY"] = (short)2;
                });
            }
            return null;
        };
        Assert.Equal(200, (await Api.Put("camera/binning", Body("""{"x":2,"y":2}"""))).Status);
        Assert.Equal((2, 2), (Camera.Info.BinX, Camera.Info.BinY));
        Camera.Command = (_, _) => null;
        RigApi.AssertError(await Api.Put("camera/binning", Body("""{"x":1,"y":1}""")), 500, "camera.failed", "The driver stays at binning 2x2");
    }

    [Theory]
    [InlineData("binning", """{"x":2,"y":2}""")]
    [InlineData("readout-mode", """{"mode":1}""")]
    [InlineData("readout-mode/images", """{"mode":1}""")]
    [InlineData("readout-mode/snapshots", """{"mode":1}""")]
    [InlineData("settings", """{"name":"LowNoiseMode","value":true}""")]
    public async Task What_would_spoil_a_picture_is_refused_meanwhile(string path, string body)
    {
        Camera.Driver = new SensorDriver();
        Camera.Info.IsExposing = true;
        AssertFixture("camera.busy", 409, await Api.Put($"camera/{path}", Body(body)));
        Camera.Info.IsExposing = false;
        Camera.CaptureBlock = "flat wizard";
        RigApi.AssertError(await Api.Put($"camera/{path}", Body(body)), 409, "camera.busy", "Something else in NINA takes pictures");
        Camera.CaptureBlock = null;
        Api.BusyReason = "The end-of-night shutdown is running";
        RigApi.AssertError(await Api.Put($"camera/{path}", Body(body)), 409, "camera.busy", Api.BusyReason);
        Api.BusyReason = null;
        string id = await Api.StartJob("camera/capture", Body("""{"duration":0.5}"""));
        RigApi.AssertError(await Api.Put($"camera/{path}", Body(body)), 409, "camera.busy", "camera.capture is running");
        Assert.Empty(Commands);
        Exposure.End.SetResult(FakePicture.Create());
        await Api.Ended(id);
    }

    /// <summary>The settings some drivers of PINS have.</summary>
    private sealed class SensorDriver() : FakeDriver("Simulator")
    {
        public bool HasLowNoiseMode => true;
        public bool LowNoiseMode { get; set; }
        public int FanSpeed { get; set; } = 3;
        public int MaxFanSpeed => 10;
        public int USBLimit { get; set; } = 40;
    }

    [Fact]
    public async Task Settings_of_the_driver()
    {
        var driver = new SensorDriver();
        Camera.Driver = driver;
        await SendFixture("camera.settings");
        await SendFixture("camera.setSetting");
        Assert.True(driver.LowNoiseMode);
        // The fan may change while the camera exposes
        Camera.Info.IsExposing = true;
        Assert.Equal(200, (await Api.Put("camera/settings", Body("""{"name":"FanSpeed","value":7}"""))).Status);
        Assert.Equal(7, driver.FanSpeed);
        RigApi.AssertError(await Api.Put("camera/settings", Body("""{"name":"USBLimit","value":7}""")), 404, "camera.noSuchSetting");
        RigApi.AssertError(await Api.Put("camera/settings", Body("""{"name":"LEDLights","value":true}""")), 501, "camera.notSupported");
    }

    [Fact]
    public async Task A_driver_that_fails_or_hangs_answers_for_itself()
    {
        using var hangs = new ManualResetEventSlim();
        Camera.Command = (_, _) => throw new InvalidOperationException("driver gone");
        RigApi.AssertError(await Api.Put("camera/dew-heater", Body("""{"enabled":true}""")), 500, "camera.failed", "driver gone");
        Camera.Command = (method, _) =>
        {
            if (method.Name == "SetDewHeater") hangs.Wait();
            return null;
        };
        RigApi.AssertError(await Api.Put("camera/dew-heater", Body("""{"enabled":true}""")), 500, "camera.notResponding");
        RigApi.AssertError(await Api.Put("camera/usb-limit", Body("""{"limit":50}""")), 500, "camera.notResponding");
        // A stop still gets through
        Assert.Equal(200, (await Api.Post("camera/abort-exposure")).Status);
        hangs.Set();
    }
}

[Collection(HostCollection.Name)]
public sealed class CoolingApiTests : CameraApiTest
{
    private readonly List<string> ramps = new();
    private TaskCompletionSource<bool> end = new();
    private Task canceling = Task.CompletedTask;
    private IProgress<ApplicationStatus>? progress;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Camera.Command = (method, args) => method.Name switch
        {
            "CoolCamera" => Ramp($"cool {args![0]} {args[1]}", args),
            "WarmCamera" => Ramp($"warm {args![0]}", args),
            _ => null
        };
    }

    /// <summary>As NINA: once canceled it sets the target to the present temperature, and only then the flag goes down.</summary>
    private async Task<bool> Ramp(string name, object?[] args)
    {
        TaskCompletionSource<bool> finished = end;
        lock (ramps) ramps.Add(name);
        progress = (IProgress<ApplicationStatus>)args[^2]!;
        Camera.Connection.TempChangeRunning = true;
        try
        {
            return await finished.Task.WaitAsync((CancellationToken)args[^1]!);
        }
        catch (OperationCanceledException)
        {
            await canceling;
            lock (ramps) ramps.Add($"{name.Split(' ')[0]} canceled");
            throw;
        }
        finally
        {
            Camera.Connection.TempChangeRunning = false;
        }
    }

    [Fact]
    public async Task Cooling_reports_how_far_it_is()
    {
        string id = await Api.StartJob("camera/cool", Body("""{"temperature":-10,"minutes":2.5}"""));
        await RigApi.Until(() => ramps.Count == 1);
        Assert.Equal("cool -10 00:02:30", ramps[0]);
        progress!.Report(new ApplicationStatus { Status = "Cooling", Progress = 0.25 });
        await RigApi.Until(async () => (await Api.Job(id))["progress"] != null);
        await AssertJobs("jobs.cooling");
        end.SetResult(true);
        RigApi.AssertSucceeded(await Api.Ended(id));
    }

    [Fact]
    public async Task Without_minutes_the_time_set_in_NINA_counts()
    {
        end.SetResult(true);
        await Api.RunJob("camera/cool", Body("""{"temperature":-10}"""));
        await Api.RunJob("camera/warm");
        // Minus one is NINA's "not set"
        Assert.Equal(["cool -10 00:10:00", "warm 00:00:00"], ramps);
    }

    /// <summary>The ramp before would otherwise overwrite the new target (FEHLERLISTE 23).</summary>
    [Theory]
    [InlineData("camera/cool", """{"temperature":-20}""", "cool -20 00:10:00")]
    [InlineData("camera/warm", """{"minutes":5}""", "warm 00:05:00")]
    public async Task A_new_ramp_begins_when_the_old_one_has_really_ended(string path, string body, string expected)
    {
        var ending = new TaskCompletionSource();
        canceling = ending.Task;
        string first = await Api.StartJob("camera/cool", Body("""{"temperature":-10}"""));
        await RigApi.Until(() => ramps.Count == 1);
        string second = await Api.StartJob(path, Body(body));
        await Task.Delay(300);
        Assert.Single(ramps);
        ending.SetResult();
        await RigApi.Until(() => ramps.Count == 3);
        Assert.Equal(["cool -10 00:10:00", "cool canceled", expected], ramps);
        Assert.Equal("canceled", (string?)(await Api.Ended(first))["state"]);
        end.SetResult(true);
        RigApi.AssertSucceeded(await Api.Ended(second));
    }

    [Fact]
    public async Task A_target_that_is_not_reached_is_an_error()
    {
        end.SetResult(false);
        AssertFixture("camera.notReached", await Api.RunJob("camera/cool", Body("""{"temperature":-10}""")));
        end = new();
        end.SetException(new NullReferenceException());
        Assert.Equal("camera.failed", (string?)(await Api.RunJob("camera/warm"))["error"]!["code"]);
        Camera.Command = (_, _) =>
        {
            Camera.Use(false);
            throw new NullReferenceException();
        };
        RigApi.AssertFailed(await Api.RunJob("camera/warm"), "camera.notConnected");
    }

    [Fact]
    public async Task Cooling_does_not_keep_anybody_from_taking_pictures()
    {
        string cooling = await Api.StartJob("camera/cool", Body("""{"temperature":-10}"""));
        Exposure.End.SetResult(FakePicture.Create());
        RigApi.AssertSucceeded(await Api.RunJob("camera/capture", Body("""{"duration":0.5}""")), $$"""{"image":"{{Api.Session}}-p1"}""");
        Assert.Equal("running", (string?)(await Api.Job(cooling))["state"]);
        Assert.Equal(200, (await Api.Post("camera/stop-temperature-change")).Status);
        Assert.Equal("canceled", (string?)(await Api.Ended(cooling))["state"]);
        Assert.False(Camera.Connection.TempChangeRunning);
    }

    /// <summary>NINA changes the target every 15 s and would leave out the last step.</summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(0.2, 15)]
    [InlineData(1, 60)]
    [InlineData(1.2, 75)]
    [InlineData(10, 600)]
    public void A_ramp_ends_with_a_whole_step(double minutes, double seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), CameraCommands.RampTime(minutes));

    /// <summary>The shutdown at the end of the night warms by itself.</summary>
    [Fact]
    public async Task The_shutdown_can_end_a_ramp()
    {
        string cooling = await Api.StartJob("camera/cool", Body("""{"temperature":-10,"minutes":60}"""));
        await RigApi.Until(() => ramps.Count == 1);
        Assert.True(await CameraCommands.EndRampAsync("camera", Camera.Mediator, default));
        Assert.NotEqual("running", (string?)(await Api.Ended(cooling))["state"]);
        Assert.Equal("cool canceled", ramps[^1]);
    }

    [Fact]
    public async Task One_started_by_hand_is_ended_but_not_that_of_a_sequence()
    {
        Camera.Connection.TempChangeRunning = true;
        Camera.Connection.CancelCoolCamCommand.WhenPressed = _ => Camera.Connection.TempChangeRunning = false;
        end.SetResult(true);
        RigApi.AssertSucceeded(await Api.RunJob("camera/cool", Body("""{"temperature":-10}""")));
        Assert.Single(Camera.Connection.CancelCoolCamCommand.Presses);

        Camera.Connection.CancelCoolCamCommand.WhenPressed = _ => { };
        Camera.Connection.TempChangeRunning = true;
        RigApi.AssertFailed(await Api.RunJob("camera/cool", Body("""{"temperature":-10}""")), "camera.busy");
        RigApi.AssertError(await Api.Post("camera/stop-temperature-change"), 409, "camera.busy");
        Assert.Single(ramps);
    }

    /// <summary>NINA would keep the present temperature if it was canceled, and the sensor would stay warm all night.</summary>
    [Fact]
    public async Task When_the_time_is_up_the_camera_goes_on_to_the_temperature_that_was_wanted()
    {
        var time = new ManualTimeProvider();
        using var state = new LiveState(new Dictionary<string, bool>(), time);
        using var jobs = new Jobs(state, _ => { }, time);
        var commands = new CameraCommands("camera", RigDevices.Camera, Camera.Mediator, new CameraBlock("camera", Camera.Mediator, () => false),
            Rig.Mediators, jobs, new DriverCalls(_ => { }), new OtherUsers(_ => null, () => false));
        string id = ((JobStarted)commands.Cool(-10, 5).Body).JobId;
        JobInfo Job() => (JobInfo)jobs.Get(id).Body;
        await RigApi.Until(() => ramps.Count == 1);
        for (int i = 0; i < 100 && Job().State == JobInfo.Running; i++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(10);
        }
        Assert.Equal((JobInfo.Failed, "camera.timeout"), (Job().State, Job().Error?.Code));
        Assert.Single(ramps);
        Assert.True(Camera.TempChangeRunning);
        // The user can still end it
        Assert.Equal(200, (await commands.StopTemperatureChangeAsync()).Status);
        await RigApi.Until(() => ramps.Count == 2);
        Assert.Equal("cool canceled", ramps[1]);
    }

    /// <summary>The web server restarts when its port changes; what it has started goes on.</summary>
    [Fact]
    public async Task One_of_before_a_restart_of_the_server_is_ended()
    {
        await Api.StartJob("camera/cool", Body("""{"temperature":-10}"""));
        await RigApi.Until(() => ramps.Count == 1);
        await Api.DisposeAsync();
        await using RigApi second = await RigApi.StartAsync(Rig);
        Assert.Empty((await second.State())["topics"]!["jobs"]!.AsArray());
        string id = await second.StartJob("camera/warm");
        await RigApi.Until(() => ramps.Count == 3);
        Assert.Equal("cool canceled", ramps[1]);
        end.SetResult(true);
        RigApi.AssertSucceeded(await second.Ended(id));
    }
}
