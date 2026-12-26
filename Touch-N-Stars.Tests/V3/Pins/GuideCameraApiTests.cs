using System.Text.Json.Nodes;
using NINA.Equipment.Model;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>The second camera of PINS: exposing and cooling, without anything the main one does afterwards.</summary>
[Collection(HostCollection.Name)]
public sealed class GuideCameraApiTests : CameraApiTest
{
    private FakeCamera guideCamera = null!;
    private FakeExposure exposure = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        guideCamera = Rig.GuideCamera;
        FakeCameraDriver driver = Prepare(guideCamera);
        driver["BinX"] = driver["BinY"] = (short)2;
        exposure = new FakeExposure(guideCamera) { IsAbortedByNina = false };
        var others = guideCamera.Command!;
        Task<NINA.Image.Interfaces.IExposureData?>? taken = null;
        guideCamera.Command = (method, args) => method.Name switch
        {
            "Capture" => taken = exposure.Run((CaptureSequence)args![0]!, (CancellationToken)args[1]!),
            "Download" => taken,
            _ => others(method, args)
        };
    }

    [Fact]
    public async Task It_takes_a_picture()
    {
        guideCamera.Info.CanSetGain = true;
        exposure.End.SetResult(FakePicture.Create());
        await SendFixture("guidecamera.capture");
        RigApi.AssertSucceeded(await Api.Ended($"{Api.Session}-1"), $$"""{"image":"{{Api.Session}}-p1"}""");
        CaptureSequence sequence = Assert.Single(exposure.Started);
        Assert.Equal((1, 100, "2x2"), (sequence.ExposureTime, sequence.Gain, sequence.Binning.Name));
        Assert.Empty(Exposure.Started);
        Assert.Equal(200, (await Api.Send("GET", $"images/{Api.Session}-p1/statistics")).Status);
    }

    [Fact]
    public async Task An_exposure_is_aborted_in_the_driver()
    {
        string id = await Api.StartJob("guidecamera/capture", Body("""{"duration":5}"""));
        await WaitForStep(id, "exposing");
        // Nothing else makes the guider wait
        Assert.NotNull(guideCamera.CaptureBlock);
        Assert.Equal(200, (await Api.Post("guidecamera/abort-exposure")).Status);
        Assert.Equal("canceled", (string?)(await Api.Ended(id))["state"]);
        Assert.Contains("AbortExposure", Commands);
        Assert.False(guideCamera.Info.IsExposing);
        Assert.Null(guideCamera.CaptureBlock);
    }

    [Fact]
    public async Task A_camera_that_never_delivers_is_free_again()
    {
        exposure.End.SetException(new InvalidOperationException("Camera Timeout"));
        RigApi.AssertFailed(await Api.RunJob("guidecamera/capture", Body("""{"duration":5}""")), "guidecamera.failed", "Camera Timeout");
        Assert.False(guideCamera.Info.IsExposing);
        Assert.Null(guideCamera.CaptureBlock);
    }

    /// <summary>With the focal length of the main telescope the solver would not find it, or find it in the wrong place.</summary>
    [Fact]
    public async Task Its_pictures_are_not_solved()
    {
        exposure.End.SetResult(FakePicture.Create());
        JsonNode job = await Api.RunJob("guidecamera/capture", Body("""{"duration":0.5}"""));
        AssertFixture("images.guideScopeUnknown", 409, await Api.Post($"images/{job["result"]!["image"]}/solve"));
    }

    [Fact]
    public async Task The_guider_keeps_it_but_nobody_else()
    {
        guideCamera.CaptureBlock = "guider";
        RigApi.AssertError(await Api.Post("guidecamera/capture", Body("""{"duration":5}""")), 409, "guidecamera.busy", "Something else in NINA takes pictures");
        guideCamera.CaptureBlock = null;
        // An autofocus and the main camera are none of its business
        Rig.Focuser.Consumers.ToList().ForEach(consumer => consumer.AutoFocusRunStarting());
        Camera.Info.IsExposing = true;
        exposure.End.SetResult(FakePicture.Create());
        Assert.Equal("succeeded", (string?)(await Api.RunJob("guidecamera/capture", Body("""{"duration":0.5}""")))["state"]);
        Assert.Equal(200, (await Api.Put("guidecamera/binning", Body("""{"x":2,"y":2}"""))).Status);
        RigApi.AssertError(await Api.Put("camera/binning", Body("""{"x":2,"y":2}""")), 409, "camera.busy");
    }

    [Fact]
    public async Task Both_cool_at_the_same_time()
    {
        var end = new TaskCompletionSource<bool>();
        guideCamera.Command = Camera.Command = (method, _) => method.Name == "CoolCamera" ? end.Task : null;
        string main = await Api.StartJob("camera/cool", Body("""{"temperature":-10}"""));
        string guide = await Api.StartJob("guidecamera/cool", Body("""{"temperature":-5}"""));
        end.SetResult(true);
        foreach (string id in new[] { main, guide }) RigApi.AssertSucceeded(await Api.Ended(id));
    }

    [Fact]
    public async Task Without_a_connection()
    {
        guideCamera.Use(false);
        RigApi.AssertError(await Api.Post("guidecamera/capture", Body("""{"duration":5}""")), 409, "guidecamera.notConnected");
        RigApi.AssertError(await Api.Post("guidecamera/warm"), 409, "guidecamera.notConnected");
    }
}
