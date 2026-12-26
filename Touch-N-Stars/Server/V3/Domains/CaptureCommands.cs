#region "copyright"

/*
    Copyright © 2025 Christian Palm (christian@palm-family.de)
    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/.
*/

#endregion "copyright"

using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Core.Utility;
using NINA.Equipment.Model;
using NINA.Image.Interfaces;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>What a client wants of a picture with the main camera.</summary>
/// <param name="Duration">Seconds.</param>
/// <param name="Gain">Null for the one set in NINA.</param>
internal sealed record CaptureOptions(double Duration, int? Gain, bool Save, bool Solve, bool DetectStars, string TargetName);

internal sealed record CaptureProgress([property: JsonPropertyName("step")] string Step)
{
    public const string Waiting = "waiting";
    public const string Exposing = "exposing";
    public const string Downloading = "downloading";
    public const string Processing = "processing";
    public const string Saving = "saving";
    public const string Solving = "solving";

    [JsonPropertyName("exposureEndsAt")] public DateTime? ExposureEndsAt { get; init; }

    /// <summary>The picture, as soon as there is one.</summary>
    [JsonPropertyName("image")] public string Image { get; init; }
}

/// <summary>One of the things done with a picture. Its failure is not one of the capture.</summary>
internal sealed record CaptureStep([property: JsonPropertyName("state")] string State)
{
    [JsonPropertyName("result")] public object Result { get; init; }
    [JsonPropertyName("error")] public ErrorInfo Error { get; init; }
}

/// <summary>Only what was asked for is not null.</summary>
internal sealed record CaptureResult([property: JsonPropertyName("image")] string Image)
{
    [JsonPropertyName("stars")] public CaptureStep Stars { get; init; }
    [JsonPropertyName("save")] public CaptureStep Save { get; init; }
    [JsonPropertyName("solve")] public CaptureStep Solve { get; init; }
}

/// <summary>In pixels, unless the star detection of a plugin measures in arcseconds.</summary>
internal sealed record StarsResult(
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("hfr")] double? Hfr,
    [property: JsonPropertyName("hfrStDev")] double? HfrStDev);

/// <summary>Takes a picture with a camera, the main one or the guide camera of PINS. The calls are those of the ninaAPI by Christian Palm.</summary>
internal sealed class CaptureCommands(
    string topic, RigDevices device, ICameraMediator camera, CameraBlock block, Mediators nina, Jobs jobs, DriverCalls drivers, OtherUsers others,
    ImagesSource images, PictureSolver solver)
{
    /// <summary>For waiting until a sequence has finished its exposure, the download, and solving.</summary>
    private static readonly TimeSpan Overhead = TimeSpan.FromHours(1);

    private static readonly TimeSpan LookInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>NINA sets the end when it starts the exposure, a moment before it is seen here.</summary>
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan AbortTakes = TimeSpan.FromSeconds(3);

    private readonly string captureJob = $"{topic}.capture";
    private volatile bool isExposing;

    private bool IsConnected => camera.GetInfo()?.Connected == true;

    private CommandResult Start(double duration, int? gain, Func<JobContext, Task<object>> work) => jobs.Start(
        new JobPlan(captureJob, [topic], work)
        {
            Timeout = TimeSpan.FromSeconds(duration) + Overhead,
            // Somebody who has just chosen a filter wants the picture with it
            WaitsFor = topic == "camera" ? [FilterWheelCommands.ChangeFilterJob] : []
        },
        () => IsConnected ? block.Check() ?? others.Refuse(topic, device) ?? CheckGain(gain) : Devices.NotConnected(topic));

    private CommandResult CheckGain(int? gain)
    {
        if (gain == null) return null;
        CameraInfo info = camera.GetInfo();
        if (!info.CanSetGain) return Devices.NotSupported(topic, "change its gain");
        // Those with a list of gains have no range
        bool hasRange = info.GainMax > info.GainMin && info.Gains is not { Count: > 0 };
        return hasRange && (gain < info.GainMin || gain > info.GainMax)
            ? CommandResult.Failed(409, $"{topic}.outOfRange", $"The gain is from {info.GainMin} to {info.GainMax}")
            : null;
    }

    /// <summary>
    /// With the main camera. Unlike NINA's own button it does not lock the camera, because a sequence could not be started
    /// then. NINA itself lets one exposure wait for the other.
    /// </summary>
    public CommandResult Capture(CaptureOptions options) => Start(options.Duration, options.Gain, job => StoppableWork.Capture.RunAsync(job.Token, async token =>
    {
        // Also when the shutdown at the end of the night stops it
        using CancellationTokenRegistration stopped = token.Register(() => jobs.CancelTypes(captureJob));
        // While it waited for the filter wheel the shutdown could not see it
        others.ThrowIfBusy(topic, device);
        IImageData data = await ExposeAsync(options.Duration, options.Gain, job,
            sequence => nina.Imaging.CaptureImage(sequence, job.Token, Devices.Progress(nina), options.TargetName)).ConfigureAwait(false);
        return await FinishAsync(images.Pictures.AddCaptured(topic, data), options, job).ConfigureAwait(false);
    }));

    /// <summary>
    /// With the guide camera, for which NINA has no more than the exposure itself. Nothing makes the guider wait for it
    /// except this lock, which no sequence needs.
    /// </summary>
    public CommandResult CaptureOnly(double duration, int? gain) => Start(duration, gain, async job =>
    {
        block.Take();
        try
        {
            IImageData data = await ExposeAsync(duration, gain, job, async sequence =>
            {
                await camera.Capture(sequence, job.Token, Devices.Progress(nina)).ConfigureAwait(false);
                return await camera.Download(job.Token).ConfigureAwait(false);
            }).ConfigureAwait(false);
            return new CaptureResult(images.Pictures.AddCaptured(topic, data).Id);
        }
        finally
        {
            block.Release();
        }
    });

    private async Task<IImageData> ExposeAsync(double duration, int? gain, JobContext job, Func<CaptureSequence, Task<IExposureData>> expose)
    {
        // The one of NINA lags behind the driver
        var driver = camera.GetDevice() as ICamera;
        CameraInfo info = camera.GetInfo();
        var binning = new BinningMode(driver?.BinX ?? info.BinX, driver?.BinY ?? info.BinY);
        // Without a filter NINA leaves the wheel alone and writes down the present one
        var sequence = new CaptureSequence(duration, CaptureSequence.ImageTypes.SNAPSHOT, null, binning, 1) { Gain = gain ?? -1 };
        return await Devices.WhileConnected(topic, () => IsConnected, async () =>
        {
            Task<IExposureData> exposure = expose(sequence);
            DateTime? endsAt = await FollowAsync(exposure, duration, job).ConfigureAwait(false);
            IExposureData taken;
            try
            {
                // NINA returns nothing when the camera was disconnected
                taken = await exposure.ConfigureAwait(false) ?? throw new InvalidOperationException("The camera has not delivered a picture");
            }
            // NINA itself aborts a canceled one of the main camera. The one it shows then may already be that of a sequence
            catch (Exception ex) when (topic != "camera" || ex is not OperationCanceledException)
            {
                await EndFailedAsync(endsAt, duration).ConfigureAwait(false);
                throw;
            }
            return await taken.ToImageData(Devices.Progress(nina), job.Token).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// After some failures, such as a driver that never delivers, NINA goes on showing the camera as exposing, and it would be
    /// busy for everybody until somebody aborts. The exposure of a sequence that has begun meanwhile is left alone.
    /// </summary>
    /// <param name="endsAt">Of the exposure that failed, null if it was never seen.</param>
    private Task EndFailedAsync(DateTime? endsAt, double duration) => drivers.RunAsync(topic, () =>
    {
        CameraInfo info = camera.GetInfo();
        if (IsConnected && info.IsExposing && (endsAt == null ? IsOurs(info, duration) : info.ExposureEndTime == endsAt)) camera.AbortExposure();
        return Task.FromResult(Devices.Done);
    }, urgent: true);

    /// <summary>
    /// NINA does not say whose exposure it shows. Only to be asked when an exposure is new: what is left of a longer one
    /// has the same length at some moment.
    /// </summary>
    private static bool IsOurs(CameraInfo info, double duration) =>
        (info.ExposureEndTime - DateTime.Now - TimeSpan.FromSeconds(duration)).Duration() < Tolerance;

    /// <summary>Tells the clients how far it is. NINA says nothing itself, and the exposure it shows may be one of a sequence.</summary>
    /// <returns>The end of the exposure as NINA shows it, null if it was not seen.</returns>
    private async Task<DateTime?> FollowAsync(Task exposure, double duration, JobContext job)
    {
        DateTime? endsAt = null;
        DateTime judged = default;
        string step = CaptureProgress.Waiting;
        job.Report(new CaptureProgress(step));
        try
        {
            while (await Task.WhenAny(exposure, Task.Delay(LookInterval)).ConfigureAwait(false) != exposure)
            {
                CameraInfo info = camera.GetInfo();
                bool isNew = info.IsExposing && info.ExposureEndTime != judged;
                if (isNew) judged = info.ExposureEndTime;
                if (step == CaptureProgress.Waiting && isNew && IsOurs(info, duration))
                {
                    isExposing = true;
                    endsAt = info.ExposureEndTime;
                    step = CaptureProgress.Exposing;
                    job.Report(new CaptureProgress(step) { ExposureEndsAt = endsAt });
                }
                else if (step == CaptureProgress.Exposing && !info.IsExposing)
                {
                    isExposing = false;
                    step = CaptureProgress.Downloading;
                    job.Report(new CaptureProgress(step));
                }
            }
        }
        finally
        {
            isExposing = false;
        }
        return endsAt;
    }

    /// <summary>From here on there is a picture: whatever happens, and also if the rest is canceled, the client gets it.</summary>
    private async Task<object> FinishAsync(Picture picture, CaptureOptions options, JobContext job)
    {
        void Report(string step) => job.Report(new CaptureProgress(step) { Image = picture.Id });

        Report(CaptureProgress.Processing);
        // Not canceled, because saving needs it
        Task<IRenderedImage> prepared = Task.Run(() => nina.Imaging.PrepareImage(picture.Data,
            new PrepareImageParameters(true, options.DetectStars ? true : null), CancellationToken.None));

        Task<SaveResult> saving = null;
        CaptureStep save = null;
        if (options.Save)
        {
            save = await RunAsync(job, "images.saveFailed", async () =>
            {
                saving = await images.SaveAsync(picture.Data, prepared, Devices.Progress(nina), job.Token).ConfigureAwait(false);
                return null;
            }).ConfigureAwait(false);
        }

        CaptureStep stars = await RunAsync(job, "images.processingFailed", async () =>
        {
            await prepared.WaitAsync(job.Token).ConfigureAwait(false);
            IStarDetectionAnalysis found = picture.Data.StarDetectionAnalysis;
            return new StarsResult(found?.DetectedStars ?? 0, Known(found?.HFR), Known(found?.HFRStDev));
        }).ConfigureAwait(false);

        if (saving != null)
        {
            Report(CaptureProgress.Saving);
            save = await RunAsync(job, "images.saveFailed", async () => await saving.WaitAsync(job.Token).ConfigureAwait(false)).ConfigureAwait(false);
            // NINA has it in its queue and saves it nevertheless
            if (save.State == JobInfo.Canceled) save = new CaptureStep(JobInfo.Running);
        }

        CaptureStep solve = null;
        if (options.Solve)
        {
            Report(CaptureProgress.Solving);
            solve = await RunAsync(job, "images.solveFailed", async () => await solver.SolveAsync(picture, job.Token).ConfigureAwait(false)).ConfigureAwait(false);
        }
        return new CaptureResult(picture.Id) { Stars = options.DetectStars ? stars : null, Save = save, Solve = solve };
    }

    private static async Task<CaptureStep> RunAsync(JobContext job, string code, Func<Task<object>> work)
    {
        if (job.Token.IsCancellationRequested) return new CaptureStep(JobInfo.Canceled);
        try
        {
            return new CaptureStep(JobInfo.Succeeded) { Result = await work().ConfigureAwait(false) };
        }
        catch (OperationCanceledException) when (job.Token.IsCancellationRequested)
        {
            return new CaptureStep(JobInfo.Canceled);
        }
        catch (Exception ex)
        {
            string known = ex switch
            {
                JobFailedException failed => failed.Code,
                TimeoutException => "images.timeout",
                _ => code
            };
            return new CaptureStep(JobInfo.Failed) { Error = new ErrorInfo(known, ex.Message) };
        }
    }

    private static double? Known(double? value) => value > 0 && double.IsFinite(value.Value) ? value : null;

    /// <summary>
    /// Ends the picture of a client, and nothing else: never the exposure of a sequence or an autofocus, unless the client
    /// says that it means them.
    /// </summary>
    public Task<CommandResult> AbortAsync(bool others)
    {
        bool isOurs = jobs.IsAtWork(captureJob), wasExposing = isExposing;
        jobs.CancelTypes(captureJob);
        return drivers.RunAsync(topic, async () =>
        {
            if (!IsConnected) return isOurs ? Devices.Done : Devices.NotConnected(topic);
            if (isOurs)
            {
                // Canceling the job makes NINA stop the camera
                for (int looks = (int)(AbortTakes / LookInterval); looks > 0 && wasExposing && isExposing; looks--)
                {
                    await Task.Delay(LookInterval).ConfigureAwait(false);
                }
                if (!wasExposing || !isExposing) return Devices.Done;
            }
            else
            {
                if (camera.GetInfo()?.IsExposing != true) return Devices.Done;
                if (!others) return CommandResult.Failed(409, $"{topic}.exposureOfOthers", "Something else in NINA has started this exposure");
            }
            camera.AbortExposure();
            return Devices.Done;
        }, urgent: true);
    }
}
