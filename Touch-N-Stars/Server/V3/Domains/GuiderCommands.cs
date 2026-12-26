using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NINA.Equipment.Equipment;
using NINA.Equipment.Interfaces;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Platform;

namespace TouchNStars.Server.V3.Domains;

/// <summary>The guide steps since the start, for a client that has those up to a certain one.</summary>
internal sealed record GuideHistory(
    [property: JsonPropertyName("session")] string Session, double PixelScale, int Count, int MaxSize, IReadOnlyList<GuideStepEntry> Steps);

/// <summary>Starting and stopping the guider, PHD2 as well as the one of PINS, and what it has done.</summary>
internal sealed class GuiderCommands(
    Mediators nina, Jobs jobs, DriverCalls calls, OtherUsers others, INinaLog log, RigRecorder recorder, string session)
{
    private const string Topic = "guider";
    public const string StartJob = Topic + ".start";

    /// <summary>Three attempts, each with a calibration that has to creep over the sky near the pole.</summary>
    private static readonly TimeSpan StartTimeout = TimeSpan.FromHours(1);

    /// <summary>PHD2 has 3 seconds to say what it does and twice 10 to stop.</summary>
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(25);

    private static readonly TimeSpan LookInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>The state follows a moment after the answer.</summary>
    private const int LooksForStop = 10;

    /// <summary>How often to look whether a canceled start returns before the guider is stopped all the same.</summary>
    private const int LooksForCanceledStart = 10;

    /// <summary>Where the guiders of NINA and PINS write why they did not start.</summary>
    private static readonly string[] LogFiles = ["GuiderVM.cs", "PHD2Guider.cs", "InternalGuider.cs"];

    private readonly ConnectErrors errors = new(log);

    private bool IsConnected => nina.Guider.GetInfo()?.Connected == true;

    private string State => (nina.Guider.GetDevice() as IGuider)?.State;

    private bool IsActive => State is "Guiding" or "Calibrating" or "LostLock" or "Paused";

    public CommandResult Start(bool calibrate) => jobs.Start(
        new JobPlan(StartJob, [Topic], job => StoppableWork.GuidingStart.RunAsync(job.Token, token => StartAsync(calibrate, token)))
        {
            Timeout = StartTimeout,
            // It has to stop the guider as well
            CancelGrace = StopLimit + StopLimit
        }, () =>
        {
            if (!IsConnected) return Devices.NotConnected(Topic);
            string state = State;
            if (state == "Calibrating") return Jobs.Busy(Topic, "The guider is calibrating");
            // PHD2 would go on guiding and say yes
            if (state == "Guiding" && calibrate) return CommandResult.Failed(409, $"{Topic}.isGuiding", "Stop guiding before a calibration");
            return others.Refuse(Topic, RigDevices.Mount | RigDevices.GuideCamera);
        });

    private async Task<object> StartAsync(bool calibrate, CancellationToken token)
    {
        using ConnectErrors.Watch watch = errors.Listen(LogFiles);
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<bool> starting = Task.Run(() => nina.Guider.StartGuiding(calibrate, Devices.Progress(nina), lost.Token), CancellationToken.None);
        int looks = LooksForCanceledStart;
        while (await Task.WhenAny(starting, Task.Delay(LookInterval, CancellationToken.None)).ConfigureAwait(false) != starting)
        {
            if (!IsConnected)
            {
                // PHD2 was closed: NINA would wait for its answer
                _ = lost.CancelAsync();
                throw Devices.ConnectionLost(Topic);
            }
            if (token.IsCancellationRequested && looks-- <= 0) break;
        }
        // NINA only stops waiting, whatever it answers: PHD2 would go on calibrating and guide
        if (token.IsCancellationRequested)
        {
            await StopCanceledAsync().ConfigureAwait(false);
            throw new OperationCanceledException(token);
        }
        if (await starting.ConfigureAwait(false)) return null;
        if (!IsConnected) throw Devices.ConnectionLost(Topic);
        throw new JobFailedException($"{Topic}.startFailed", watch.OwnReason ?? "The guider did not start guiding");
    }

    private async Task StopCanceledAsync()
    {
        try
        {
            await StopNowAsync().ConfigureAwait(false);
            for (int looks = LooksForStop; looks > 0; looks--)
            {
                if (!IsActive) return;
                await Task.Delay(LookInterval).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            throw new JobFailedException($"{Topic}.notStopped", ex.Message) { NotStopped = true };
        }
        throw new JobFailedException($"{Topic}.notStopped", NotStopped) { NotStopped = true };
    }

    private string NotStopped => $"The guider does not stop, its state is {State}";

    /// <summary>Whatever it does and whoever started it, also during a calibration.</summary>
    public Task<CommandResult> StopAsync()
    {
        jobs.CancelTypes(StartJob);
        return calls.RunAsync(Topic, async () =>
        {
            V3Platform.CancelGuidingStart();
            if (!IsConnected) return Devices.NotConnected(Topic);
            var sinceStop = Stopwatch.StartNew();
            // NINA also says no if there was nothing to stop, so only the state counts
            await StopNowAsync().ConfigureAwait(false);
            int looks = LooksForStop;
            while (true)
            {
                // Whoever gets the answer may start again at once. A start stops the guider itself once it is canceled
                bool isStarting = jobs.IsAtWork(StartJob);
                if (!isStarting && !IsActive) return Devices.Done;
                if (isStarting ? sinceStop.Elapsed > StopLimit : looks-- <= 0) break;
                await Task.Delay(LookInterval).ConfigureAwait(false);
            }
            return CommandResult.Failed(500, $"{Topic}.notStopped", jobs.IsAtWork(StartJob) ? "The start of the guider has not ended yet" : NotStopped);
        }, urgent: true, limit: StopLimit + StopLimit);
    }

    private async Task<bool> StopNowAsync()
    {
        using var timeout = new CancellationTokenSource(StopLimit);
        try
        {
            return await nina.Guider.StopGuiding(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>NINA's own object with the fields of the ninaAPI: the steps NINA shows, and its scales.</summary>
    public GuideStepsHistory Graph() => NinaViewModel.Property<GuideStepsHistory>(nina.Guider, "GuideStepsHistory");

    /// <summary>NINA's graph and its RMS; not the history.</summary>
    public CommandResult ClearGraph()
    {
        NinaViewModel.Execute(nina.Guider, "ClearGraphCommand");
        return Devices.Done;
    }

    public GuideHistory History(long after)
    {
        (IReadOnlyList<GuideStepEntry> steps, int count) = recorder.GuideSteps.After(after);
        return new GuideHistory(session, nina.Guider.GetInfo()?.PixelScale ?? double.NaN, count, RigRecorder.MaximumGuideSteps, steps);
    }
}
