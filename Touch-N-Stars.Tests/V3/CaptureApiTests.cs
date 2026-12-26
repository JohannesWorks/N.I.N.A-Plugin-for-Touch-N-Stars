using System.Text.Json.Nodes;
using NINA.Equipment.Exceptions;
using NINA.Equipment.Model;
using NINA.Image.Interfaces;
using NINA.PlateSolving;
using TouchNStars.Server.Services;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>Taking a picture: progress, result, abort, and who keeps whom from it.</summary>
[Collection(HostCollection.Name)]
public sealed class CaptureApiTests : CameraApiTest
{
    private const string Everything = """{"duration":5,"gain":100,"save":true,"solve":true,"detectStars":true,"targetName":"NGC 7000"}""";

    private void Finish(IImageData? data = null) => Exposure.End.SetResult(data ?? FakePicture.Create());

    [Fact]
    public async Task A_client_that_comes_back_finds_progress_result_and_picture()
    {
        SaveImages();
        var solving = new TaskCompletionSource();
        var solve = Rig.Solver.Solve;
        PlateSolveParameter used = null!;
        Rig.Solver.Solve = async (data, parameter, token) =>
        {
            used = parameter;
            await solving.Task;
            return await solve(data, parameter, token);
        };
        Rig.Imaging.WhilePreparing = (data, parameters) =>
        {
            Assert.True(parameters.DetectStars);
            data.StarDetectionAnalysis.DetectedStars = 812;
            data.StarDetectionAnalysis.HFR = 2.25;
            data.StarDetectionAnalysis.HFRStDev = 0.5;
            return Task.CompletedTask;
        };
        string id = await Api.StartJob("camera/capture", Body(Everything));
        await WaitForStep(id, "exposing");
        await AssertJobs("jobs.capture.exposing");
        CaptureSequence sequence = Assert.Single(Exposure.Started);
        Assert.Equal((5, 100, "SNAPSHOT", "1x1", "NGC 7000"), (sequence.ExposureTime, sequence.Gain, sequence.ImageType, sequence.Binning.Name, Exposure.TargetName));
        Assert.Null(sequence.FilterType);
        // A sequence takes this lock when it starts, and fails if somebody has it
        Assert.Null(Camera.CaptureBlock);

        Finish();
        JsonNode job = await WaitForStep(id, "solving");
        // The picture is there while the solver still works
        string picture = (string)job["progress"]!["image"]!;
        Assert.Equal(200, (await Api.Send("GET", $"images/{picture}/statistics")).Status);
        solving.SetResult();
        await Api.Ended(id);
        await AssertJobs("jobs.capture.succeeded");
        // Those of the picture: NINA multiplies the size of a pixel with the binning
        Assert.Equal((2, 7.5, 480.0), (used.Binning, used.PixelSize, used.FocalLength));
        Assert.Equal(5.5, used.Coordinates.RA, 3);
    }

    /// <summary>With the list of the plugin itself: NINA does not know that a client uses the camera.</summary>
    [Fact]
    public async Task The_old_addresses_and_the_shutdown_know_of_a_capture()
    {
        Api.AsksPlugin = true;
        string id = await Api.StartJob("camera/capture", Body(Short.ToJsonString()));
        await WaitForStep(id, "exposing");
        Assert.Contains("(capture)", ImagingActivity.BusyReason(RigDevices.Camera));
        Assert.Null(ImagingActivity.BusyReason(RigDevices.Focuser));
        await Assert.Single(new MediatorSecureObservatoryRig().RunningActivities(), activity => activity.Name == ActivityNames.Capture).Stop();
        Assert.Equal("canceled", (string?)(await Api.Ended(id))["state"]);
        Assert.Null(ImagingActivity.BusyReason(RigDevices.Camera));
    }

    [Fact]
    public async Task Only_what_was_asked_for_is_done()
    {
        Rig.Images.Enqueue = (_, _) => throw new InvalidOperationException("must not be called");
        Rig.Solver.Solve = (_, _, _) => throw new InvalidOperationException("must not be called");
        Finish();
        RigApi.AssertSucceeded(await Api.RunJob("camera/capture", Body(Short.ToJsonString())), $$"""{"image":"{{Api.Session}}-p1"}""");
        Assert.Equal((-1, "Snapshot"), (Exposure.Started[0].Gain, Exposure.TargetName));
    }

    [Fact]
    public async Task A_picture_that_cannot_be_saved_or_solved_is_still_a_picture()
    {
        SaveImages(failure: "Access to the path is denied.");
        Rig.Solver.Solve = (_, _, _) => Task.FromResult(new PlateSolveResult { Success = false });
        Finish();
        await Api.RunJob("camera/capture", Body("""{"duration":0.5,"save":true,"solve":true}"""));
        await AssertJobs("jobs.capture.partly");

        Rig.TelescopeSettings.FocalLength = double.NaN;
        Rig.Images.Enqueue = (data, _) => Task.FromException(new InvalidOperationException("no queue"));
        JsonNode result = (await Api.RunJob("camera/capture", Body("""{"duration":0.5,"save":true,"solve":true}""")))["result"]!;
        Assert.Equal("images.saveFailed", (string?)result["save"]!["error"]!["code"]);
        ContractFixtures.AssertMatches("errors/images.noFocalLength.json", result["solve"]!["error"]!.ToJsonString());

        // The star detection of a plugin fails
        Rig.Imaging.WhilePreparing = (_, _) => throw new InvalidOperationException("detector gone");
        result = (await Api.RunJob("camera/capture", Body("""{"duration":0.5,"detectStars":true}""")))["result"]!;
        Assert.Equal("""{"state":"failed","error":{"code":"images.processingFailed","message":"detector gone"}}""", result["stars"]!.ToJsonString());
        Assert.NotNull(result["image"]);
    }

    [Fact]
    public async Task A_full_disk_has_a_code_of_its_own()
    {
        const int diskFull = unchecked((int)0x80070070);
        SaveImages(failure: "There is not enough space on the disk.", errorNumber: diskFull);
        Finish();
        JsonNode result = (await Api.RunJob("camera/capture", Body("""{"duration":0.5,"save":true}""")))["result"]!;
        Assert.Equal("failed", (string?)result["save"]!["state"]);
        ContractFixtures.AssertMatches("errors/images.diskFull.json", result["save"]!["error"]!.ToJsonString());
    }

    [Fact]
    public async Task A_solver_that_throws_has_failed()
    {
        Rig.Solver.Solve = (_, _, _) => throw new FileNotFoundException("astap.exe");
        Finish();
        JsonNode result = (await Api.RunJob("camera/capture", Body("""{"duration":0.5,"solve":true}""")))["result"]!;
        Assert.Equal("""{"state":"failed","error":{"code":"images.solveFailed","message":"astap.exe"}}""", result["solve"]!.ToJsonString());
    }

    /// <summary>The mount may have moved on since the exposure.</summary>
    [Fact]
    public async Task The_solver_looks_where_the_picture_was_taken()
    {
        PlateSolveParameter used = null!;
        Rig.Solver.Solve = (_, parameter, _) => Task.FromResult(new PlateSolveResult { Success = (used = parameter) == null });
        IImageData data = FakePicture.Create();
        data.MetaData.Telescope.Coordinates = FakeRig.Position(20.75, 44.5);
        Finish(data);
        await Api.RunJob("camera/capture", Body("""{"duration":0.5,"solve":true}"""));
        Assert.Equal((20.75, 44.5), (used.Coordinates.RA, used.Coordinates.Dec));
    }

    [Fact]
    public async Task Without_a_mount_the_blind_solver_is_used()
    {
        Rig.Mount.Use(false);
        PlateSolveParameter used = null!;
        Rig.Solver.Solve = (_, parameter, _) => Task.FromResult(new PlateSolveResult { Success = (used = parameter) == null });
        Finish();
        await Api.RunJob("camera/capture", Body("""{"duration":0.5,"solve":true}"""));
        Assert.Null(used.Coordinates);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_exposure_is_aborted(bool asJob)
    {
        string id = await Api.StartJob("camera/capture", Body(Everything));
        await WaitForStep(id, "exposing");
        Assert.Equal(200, (asJob ? await Api.Send("DELETE", $"jobs/{id}") : await Api.Post("camera/abort-exposure")).Status);
        JsonNode job = await Api.Ended(id);
        Assert.Equal("canceled", (string?)job["state"]);
        Assert.Equal(1, Exposure.Aborts);
        // NINA stops the camera itself when its exposure is canceled
        Assert.DoesNotContain("AbortExposure", Commands);
        Assert.Null(Camera.CaptureBlock);
    }

    [Fact]
    public async Task A_camera_that_does_not_stop_is_told_directly()
    {
        Exposure.IgnoresCancellation = true;
        string id = await Api.StartJob("camera/capture", Body(Everything));
        await WaitForStep(id, "exposing");
        Assert.Equal(200, (await Api.Post("camera/abort-exposure")).Status);
        Assert.Contains("AbortExposure", Commands);
        Finish();
        await Api.Ended(id);
    }

    [Fact]
    public async Task What_is_left_to_do_ends_but_the_picture_stays()
    {
        Rig.Images.Enqueue = (_, _) => Task.CompletedTask; // and never says a word again
        Finish();
        string id = await Api.StartJob("camera/capture", Body(Everything));
        await WaitForStep(id, "saving");
        Assert.Equal(200, (await Api.Post("camera/abort-exposure")).Status);
        JsonNode job = await Api.Ended(id);
        Assert.Equal("succeeded", (string?)job["state"]);
        Assert.Equal("""{"state":"running"}""", job["result"]!["save"]!.ToJsonString());
        Assert.Equal("""{"state":"canceled"}""", job["result"]!["solve"]!.ToJsonString());
        Assert.Equal(200, (await Api.Send("GET", $"images/{job["result"]!["image"]}/statistics")).Status);
    }

    [Fact]
    public async Task The_exposure_of_somebody_else_is_only_aborted_on_purpose()
    {
        Camera.Info.IsExposing = true;
        AssertFixture("camera.exposureOfOthers", 409, await Api.Post("camera/abort-exposure"));
        Assert.Empty(Commands);
        Assert.Equal(200, (await Api.Post("camera/abort-exposure", Body("""{"others":true}"""))).Status);
        Assert.Equal(["AbortExposure"], Commands);
        // Nothing left to abort
        Assert.Equal(200, (await Api.Post("camera/abort-exposure")).Status);
        Assert.Single(Commands);
    }

    [Fact]
    public async Task While_somebody_else_takes_pictures_it_is_refused()
    {
        Camera.Info.IsExposing = true;
        AssertFixture("camera.busy", 409, await Api.Post("camera/capture", Body(Short.ToJsonString())));
        Camera.Info.IsExposing = false;
        Camera.CaptureBlock = "flat wizard";
        RigApi.AssertError(await Api.Post("camera/capture", Body(Short.ToJsonString())), 409, "camera.busy", "Something else in NINA takes pictures");
        Camera.CaptureBlock = null;
        string id = await Api.StartJob("camera/capture", Body("""{"duration":5}"""));
        RigApi.AssertError(await Api.Post("camera/capture", Body(Short.ToJsonString())), 409, "camera.busy", "camera.capture is running");
        RigApi.AssertError(await Api.Post("focuser/autofocus"), 409, "focuser.busy", "camera.capture is running");
        Finish();
        Assert.Equal("succeeded", (string?)(await Api.Ended(id))["state"]);
    }

    [Fact]
    public async Task A_picture_waits_for_the_filter_that_was_just_chosen()
    {
        var turning = new TaskCompletionSource<NINA.Core.Model.Equipment.FilterInfo>();
        Rig.FilterWheel.Command = (method, _) => method.Name == "ChangeFilter" ? turning.Task : null;
        await Api.StartJob("filterwheel/change-filter", Body("""{"filter":1}"""));
        Finish();
        string id = await Api.StartJob("camera/capture", Body(Short.ToJsonString()));
        await Task.Delay(300);
        Assert.Empty(Exposure.Started);
        turning.SetResult(Rig.FilterSettings.FilterWheelFilters[1]);
        Assert.Equal("succeeded", (string?)(await Api.Ended(id))["state"]);
    }

    /// <summary>NINA shows the camera as exposing for ever then, and nobody could use it any more.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_camera_that_never_delivers_is_free_again(bool wasSeen)
    {
        if (!wasSeen) Exposure.End.SetException(new CameraDownloadFailedException("Camera Timeout"));
        string id = await Api.StartJob("camera/capture", Body("""{"duration":5}"""));
        if (wasSeen)
        {
            await WaitForStep(id, "exposing");
            Exposure.End.SetException(new CameraDownloadFailedException("Camera Timeout"));
        }
        RigApi.AssertFailed(await Api.Ended(id), "camera.failed", "Camera Timeout");
        Assert.Equal(["AbortExposure"], Commands);
        Exposure.End = new();
        Finish();
        Assert.Equal("succeeded", (string?)(await Api.RunJob("camera/capture", Body(Short.ToJsonString())))["state"]);
    }

    [Fact]
    public async Task The_next_exposure_of_a_sequence_does_not_suffer_from_a_failed_one()
    {
        string id = await Api.StartJob("camera/capture", Body("""{"duration":5}"""));
        await WaitForStep(id, "exposing");
        Camera.Info.ExposureEndTime = DateTime.Now.AddSeconds(5);
        Exposure.End.SetException(new CameraDownloadFailedException("Camera Timeout"));
        RigApi.AssertFailed(await Api.Ended(id), "camera.failed");
        Assert.Empty(Commands);
        Assert.True(Camera.Info.IsExposing);
    }

    [Fact]
    public async Task A_camera_that_fails()
    {
        Exposure.End.SetException(new InvalidOperationException("Exposure failed"));
        RigApi.AssertFailed(await Api.RunJob("camera/capture", Body(Short.ToJsonString())), "camera.failed", "Exposure failed");
        Exposure.End = new();
        Exposure.End.SetResult(null);
        RigApi.AssertFailed(await Api.RunJob("camera/capture", Body(Short.ToJsonString())), "camera.failed", "The camera has not delivered a picture");
        // Stopped on the computer
        Exposure.End = new();
        Exposure.End.SetCanceled();
        Assert.Equal("canceled", (string?)(await Api.RunJob("camera/capture", Body(Short.ToJsonString())))["state"]);
        Exposure.End = new();
        string id = await Api.StartJob("camera/capture", Body(Everything));
        await WaitForStep(id, "exposing");
        Camera.Use(false);
        Exposure.End.SetException(new NullReferenceException());
        RigApi.AssertFailed(await Api.Ended(id), "camera.notConnected");
        Assert.Null(Camera.CaptureBlock);
    }

    [Fact]
    public async Task The_exposure_of_a_sequence_is_not_shown_as_the_own_one()
    {
        // The own picture waits in NINA until the other exposure has ended
        Rig.Imaging.Capture = async (sequence, token, name) =>
        {
            Camera.Info.IsExposing = true;
            Camera.Info.ExposureEndTime = DateTime.Now.AddMinutes(5);
            return await Exposure.End.Task is { } data ? FakePicture.Exposure(data) : null;
        };
        string id = await Api.StartJob("camera/capture", Body(Everything));
        await RigApi.Until(() => Camera.Info.IsExposing);
        await Task.Delay(600);
        Assert.Equal("waiting", (string?)(await Api.Job(id))["progress"]!["step"]);
        // Nor aborted with it
        Assert.Equal(200, (await Api.Post("camera/abort-exposure")).Status);
        Assert.DoesNotContain("AbortExposure", Commands);
        Finish();
        await Api.Ended(id);
    }

    /// <summary>Nothing exposes yet, so the shutdown at the end of the night has not seen it.</summary>
    [Fact]
    public async Task One_that_waited_for_the_filter_wheel_does_not_begin_during_the_shutdown()
    {
        var turning = new TaskCompletionSource<NINA.Core.Model.Equipment.FilterInfo>();
        Rig.FilterWheel.Command = (method, _) => method.Name == "ChangeFilter" ? turning.Task : null;
        await Api.StartJob("filterwheel/change-filter", Body("""{"filter":1}"""));
        string id = await Api.StartJob("camera/capture", Body(Everything));
        Api.BusyReason = "The end-of-night shutdown is running";
        turning.SetResult(Rig.FilterSettings.FilterWheelFilters[1]);
        RigApi.AssertFailed(await Api.Ended(id), "camera.busy", "The end-of-night shutdown is running");
        Assert.Empty(Exposure.Started);
    }

    /// <summary>What is left of a longer exposure is as long as the own one at some moment.</summary>
    [Fact]
    public async Task The_exposure_of_a_sequence_is_not_taken_for_the_own_one_while_it_ends()
    {
        Rig.Imaging.Capture = async (sequence, token, name) =>
        {
            Camera.Info.IsExposing = true;
            // 3 seconds are the tolerance
            Camera.Info.ExposureEndTime = DateTime.Now.AddSeconds(sequence.ExposureTime + 3.6);
            return await Exposure.End.Task.WaitAsync(token) is { } data ? FakePicture.Exposure(data) : null;
        };
        string id = await Api.StartJob("camera/capture", Body(Everything));
        await RigApi.Until(() => Camera.Info.IsExposing);
        await Task.Delay(1500);
        Assert.Equal("waiting", (string?)(await Api.Job(id))["progress"]!["step"]);
        await Api.Send("DELETE", $"jobs/{id}");
        Assert.Equal("canceled", (string?)(await Api.Ended(id))["state"]);
        Assert.DoesNotContain("AbortExposure", Commands);
    }

    /// <summary>Even one of the same length that has begun at the same moment.</summary>
    [Fact]
    public async Task Canceling_never_aborts_what_NINA_shows()
    {
        Rig.Imaging.Capture = async (sequence, token, name) =>
        {
            Camera.Info.IsExposing = true;
            Camera.Info.ExposureEndTime = DateTime.Now.AddSeconds(sequence.ExposureTime);
            return await Exposure.End.Task.WaitAsync(token) is { } data ? FakePicture.Exposure(data) : null;
        };
        string id = await Api.StartJob("camera/capture", Body(Everything));
        await WaitForStep(id, "exposing");
        await Api.Send("DELETE", $"jobs/{id}");
        Assert.Equal("canceled", (string?)(await Api.Ended(id))["state"]);
        Assert.DoesNotContain("AbortExposure", Commands);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task During_a_sequence_that_does_not_expose_a_picture_is_possible(bool isAdvanced)
    {
        // A sequence holds the camera from its start to its end
        Camera.CaptureBlock = "sequence";
        var sequencer = new FakeSequencer(FakeSequencer.Empty()) { Running = isAdvanced };
        sequencer.Simple.IsRunning = !isAdvanced;
        typeof(Mediators).GetField(nameof(Mediators.Sequence))!.SetValue(Rig.Mediators, sequencer.Mediator);
        Finish();
        JsonNode job = await Api.RunJob("camera/capture", Body(Short.ToJsonString()));
        Assert.True((string?)job["state"] == "succeeded", job.ToJsonString());
        Assert.Equal("sequence", Camera.CaptureBlock);
        Camera.Info.IsExposing = true;
        RigApi.AssertError(await Api.Post("camera/capture", Body(Short.ToJsonString())), 409, "camera.busy");
    }

    [Fact]
    public async Task The_same_request_takes_one_picture()
    {
        Finish();
        JsonObject body = Body("""{"requestId":"same","duration":0.5}""");
        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Api.Post("camera/capture", Body(body.ToJsonString()))));
        Assert.Single(answers.Select(answer => answer.Body.ToJsonString()).Distinct());
        await Api.Ended((string)answers[0].Body["jobId"]!);
        Assert.Single(Exposure.Started);
    }
}
