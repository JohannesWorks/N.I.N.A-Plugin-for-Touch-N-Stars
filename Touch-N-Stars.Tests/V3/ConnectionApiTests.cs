using System.Text.Json.Nodes;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>Searching, connecting and disconnecting, for every device there is.</summary>
[Collection(HostCollection.Name)]
public sealed class ConnectionApiTests : IAsyncLifetime
{
    private RigApi api = null!;

    public async Task InitializeAsync() => api = await RigApi.StartAsync();
    public async Task DisposeAsync() => await api.DisposeAsync();

    public static IEnumerable<object[]> Topics => FakeRig.Topics.Select(topic => new object[] { topic });

    private FakeConnection Disconnected(string topic)
    {
        api.Rig.Devices[topic].Use(false);
        return api.Rig.Devices[topic].Connection;
    }

    [Theory]
    [MemberData(nameof(Topics))]
    public async Task A_device_is_found_connected_and_disconnected(string topic)
    {
        FakeConnection nina = Disconnected(topic);
        nina.Listed.RemoveRange(1, 2);
        nina.Scanning = () =>
        {
            nina.Listed.Add(new FakeDriver("Simulator"));
            return Task.CompletedTask;
        };
        RigApi.AssertSucceeded(await api.RunJob($"{topic}/rescan"));
        (int status, JsonNode list) = await api.Send("GET", $"{topic}/devices");
        Assert.Equal(200, status);
        Assert.Equal(["No_Device", "Simulator"], list["devices"]!.AsArray().Select(device => (string?)device!["Id"]));

        string id = await api.StartJob($"{topic}/connect", new() { ["deviceId"] = "Simulator" });
        JsonNode job = await api.Ended(id);
        RigApi.AssertSucceeded(job);
        Assert.Equal($"{topic}.connect", (string?)job["type"]);
        Assert.Equal("Simulator", nina.Selected!.Id);
        Assert.Equal(1, nina.Connects);

        RigApi.AssertSucceeded(await api.RunJob($"{topic}/disconnect"));
        Assert.Equal(1, nina.Disconnects);
        Assert.Equal(1, api.Log.Listeners); // the recorder
    }

    [Theory]
    [MemberData(nameof(Topics))]
    public async Task A_connected_device_is_neither_connected_again_nor_searched(string topic)
    {
        RigApi.AssertError(await api.Post($"{topic}/connect"), 409, $"{topic}.alreadyConnected");
        RigApi.AssertError(await api.Post($"{topic}/rescan"), 409, $"{topic}.alreadyConnected");
        FakeConnection nina = api.Rig.Devices[topic].Connection;
        Assert.Equal((0, 0, 0), (nina.Connects, nina.Disconnects, nina.Rescans));
    }

    [Fact]
    public async Task Without_an_id_NINA_connects_the_device_of_the_profile()
    {
        FakeConnection nina = Disconnected("focuser");
        nina.Selected = nina.Listed[2];
        RigApi.AssertSucceeded(await api.RunJob("focuser/connect"));
        Assert.Equal("Other", nina.Selected.Id);
    }

    [Theory]
    [InlineData("No_Device")]
    [InlineData("No_Guider")]
    [InlineData(null)]
    public async Task Without_a_device_there_is_nothing_to_connect(string? chosen)
    {
        FakeConnection nina = Disconnected("guider");
        nina.Selected = chosen == null ? null : new FakeDriver(chosen);
        RigApi.AssertError(await api.Post("guider/connect"), 409, "guider.noDeviceChosen");
        if (chosen != null) RigApi.AssertError(await api.Post("guider/connect", new() { ["deviceId"] = chosen }), 409, "guider.noDeviceChosen");
        Assert.Equal(0, nina.Connects);
    }

    [Fact]
    public async Task A_device_that_is_not_listed_is_refused_and_the_choice_stays()
    {
        FakeConnection nina = Disconnected("camera");
        nina.Selected = nina.Listed[1];
        RigApi.AssertError(await api.Post("camera/connect", new() { ["deviceId"] = "Gone" }), 409, "camera.noSuchDevice");
        Assert.Equal("Simulator", nina.Selected.Id);
        Assert.Equal(0, nina.Connects);
        RigApi.AssertError(await api.Post("camera/connect", new() { ["deviceId"] = "" }), 400, "request.invalid");
    }

    [Theory]
    [InlineData("C:\\nina\\FocuserVM.cs", "Unable to connect: port COM3 is in use", null, "Unable to connect: port COM3 is in use")]
    [InlineData("/home/nina/FocuserVM.cs", "", "System.IO.IOException (0x80070005): Access to COM3 is denied", "Access to COM3 is denied")]
    [InlineData("AscomDriver.cs", "The driver is not installed", null, "The driver is not installed")]
    public async Task The_reason_of_a_failure_comes_from_the_log(string file, string message, string? nextLine, string expected)
    {
        FakeConnection nina = Disconnected("focuser");
        nina.Selected = nina.Listed[1];
        // The mediator of the test has the class FakeConnection behind it
        file = file.Replace("FocuserVM", nameof(FakeConnection));
        api.Log.Write("ERROR", file, "something of before");
        nina.Connecting = () =>
        {
            api.Log.Write("INFO", file, "Connecting");
            api.Log.Write("ERROR", file, message, nextLine);
            api.Log.Write("WARNING", file, "whatever");
            return Task.FromResult(false);
        };
        RigApi.AssertFailed(await api.RunJob("focuser/connect"), "focuser.connectFailed", expected);
        Assert.Equal(1, api.Log.Listeners); // the recorder
    }

    [Fact]
    public async Task An_error_of_somebody_else_is_no_reason_while_another_device_is_connecting()
    {
        FakeConnection focuser = Disconnected("focuser"), dome = Disconnected("dome");
        focuser.Selected = dome.Selected = dome.Listed[1];
        var end = new TaskCompletionSource<bool>();
        dome.Connecting = () => end.Task;
        string other = await api.StartJob("dome/connect");
        await RigApi.Until(() => dome.Connects == 1);
        focuser.Connecting = () =>
        {
            api.Log.Write("ERROR", "AscomDriver.cs", "Of the dome?");
            return Task.FromResult(false);
        };
        RigApi.AssertFailed(await api.RunJob("focuser/connect"), "focuser.connectFailed", "NINA could not connect the device and gave no reason");
        end.SetResult(true);
        RigApi.AssertSucceeded(await api.Ended(other));
    }

    [Fact]
    public async Task What_NINA_throws_is_the_reason()
    {
        FakeConnection nina = Disconnected("switch");
        nina.Selected = nina.Listed[1];
        nina.Connecting = () => throw new InvalidOperationException("driver gone");
        RigApi.AssertFailed(await api.RunJob("switch/connect"), "switch.connectFailed", "driver gone");
        nina.Scanning = () => throw new InvalidOperationException("no drivers");
        RigApi.AssertFailed(await api.RunJob("switch/rescan"), "switch.failed", "no drivers");
        nina.Disconnecting = () => throw new InvalidOperationException("driver gone");
        RigApi.AssertFailed(await api.RunJob("switch/disconnect"), "switch.failed", "driver gone");
    }

    [Fact]
    public async Task Connecting_can_be_canceled_also_if_NINA_does_not_listen_at_first()
    {
        FakeConnection nina = Disconnected("camera");
        nina.Selected = nina.Listed[1];
        var end = new TaskCompletionSource<bool>();
        nina.Connecting = () => end.Task;
        nina.CancelConnectCommand.WhenPressed = _ =>
        {
            if (nina.CancelConnectCommand.Presses.Count == 1) throw new ObjectDisposedException("token");
            if (nina.CancelConnectCommand.Presses.Count == 3) end.TrySetResult(false);
        };
        string id = await api.StartJob("camera/connect");
        await RigApi.Until(() => nina.Connects == 1);
        Assert.Equal(200, (await api.Send("DELETE", $"jobs/{id}")).Status);
        JsonNode job = await api.Ended(id);
        Assert.Equal("canceled", (string?)job["state"]);
        Assert.Null(job["error"]);
        Assert.Equal(3, nina.CancelConnectCommand.Presses.Count);
        Assert.Equal(202, (await api.Post("camera/connect")).Status);
    }

    [Fact]
    public async Task Searching_and_disconnecting_cannot_be_canceled()
    {
        FakeConnection nina = Disconnected("camera");
        var end = new TaskCompletionSource();
        nina.Scanning = () => end.Task;
        string id = await api.StartJob("camera/rescan");
        RigApi.AssertError(await api.Send("DELETE", $"jobs/{id}"), 409, "jobs.cannotCancel");
        RigApi.AssertError(await api.Post("camera/connect", new() { ["deviceId"] = "Simulator" }), 409, "camera.busy");
        RigApi.AssertError(await api.Post("camera/disconnect"), 409, "camera.busy");
        Assert.Null(nina.Selected);
        end.SetResult();
        RigApi.AssertSucceeded(await api.Ended(id));
    }

    /// <summary>
    /// ASCOM drivers block the thread they are called on. All at once must keep neither the server nor another device waiting.
    /// </summary>
    [Fact]
    public async Task Drivers_that_hang_hold_up_neither_the_server_nor_each_other()
    {
        using var end = new ManualResetEventSlim();
        string[] hanging = api.Rig.Devices.Keys.Where(topic => topic != "weather").ToArray();
        try
        {
            foreach (string topic in hanging)
            {
                FakeConnection nina = Disconnected(topic);
                nina.Selected = nina.Listed[1];
                nina.Connecting = () =>
                {
                    end.Wait(TimeSpan.FromSeconds(60));
                    return Task.FromResult(true);
                };
            }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            string[] ids = await Task.WhenAll(hanging.Select(topic => api.StartJob($"{topic}/connect")));
            TimeSpan answers = watch.Elapsed;
            await api.State();
            TimeSpan state = watch.Elapsed;
            Disconnected("weather");
            RigApi.AssertSucceeded(await api.RunJob("weather/connect", new() { ["deviceId"] = "Simulator" }));
            TimeSpan weather = watch.Elapsed;
            Assert.True(weather < TimeSpan.FromSeconds(4), $"Answers after {answers}, state after {state}, weather after {weather}");
            end.Set();
            foreach (string id in ids) RigApi.AssertSucceeded(await api.Ended(id));
        }
        finally
        {
            end.Set();
        }
    }

    /// <summary>The guide camera of PINS is a camera, and both write their errors from the same file.</summary>
    [Fact]
    public void An_error_that_may_be_about_the_other_camera_counts_for_neither()
    {
        var log = new FakeNinaLog();
        var errors = new Server.V3.Domains.ConnectErrors(log);
        using var camera = errors.Listen(["CameraVM.cs", "DockableVM.cs"]);
        log.Write("ERROR", "CameraVM.cs", "Before the other one");
        Assert.Equal("Before the other one", camera.Reason);
        using var guideCamera = errors.Listen(["GuideCameraVM.cs", "CameraVM.cs", "DockableVM.cs"]);
        log.Write("ERROR", "CameraVM.cs", "USB timeout");
        Assert.Equal(("Before the other one", null), (camera.Reason, guideCamera.Reason));
        log.Write("ERROR", "GuideCameraVM.cs", "No guide camera");
        Assert.Equal("No guide camera", guideCamera.Reason);
    }

    [Fact]
    public async Task The_same_request_connects_once_and_tells_the_same_job()
    {
        FakeConnection nina = Disconnected("camera");
        nina.Selected = nina.Listed[1];
        JsonNode[] answers = (await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => api.Post("camera/connect", new() { ["requestId"] = "same" }))))
            .Select(answer => answer.Body).ToArray();
        Assert.Single(answers.Select(answer => (string?)answer["jobId"]).Distinct());
        RigApi.AssertSucceeded(await api.Ended((string)answers[0]["jobId"]!));
        Assert.Equal(1, nina.Connects);
    }

    [Fact]
    public async Task An_unknown_device_has_no_address()
    {
        foreach ((string method, string path) in new[]
        {
            ("GET", "toaster/devices"), ("POST", "toaster/connect"), ("POST", "toaster/rescan"), ("POST", "toaster/disconnect"),
            ("GET", "weather/settings"), ("PUT", "dome/settings"), ("GET", "toaster/settings")
        })
        {
            RigApi.AssertError(await api.Send(method, path), 404, "request.unknownAddress");
        }
    }

#if !PINS
    [Theory]
    [InlineData("GET", "devices")]
    [InlineData("POST", "connect")]
    [InlineData("POST", "rescan")]
    [InlineData("POST", "disconnect")]
    public async Task NINA_has_no_guide_camera(string method, string command) =>
        RigApi.AssertError(await api.Send(method, $"guidecamera/{command}"), 501, "guidecamera.notAvailable");
#endif
}
