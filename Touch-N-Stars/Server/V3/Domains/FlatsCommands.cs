using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NINA.Core.Model.Equipment;
using NINA.Profile;
using NINA.Profile.Interfaces;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

internal sealed record FlatsResult([property: JsonPropertyName("runId")] string RunId);

internal sealed record TrainedSettingResult([property: JsonPropertyName("index")] int Index);

internal sealed record TrainedSettings([property: JsonPropertyName("settings")] IReadOnlyList<TrainedSetting> Settings);

/// <summary>Brightness and time NINA has found for a filter; the names are those of the ninaAPI.</summary>
internal sealed record TrainedSetting(short Filter, BinningMode Binning, int Gain, int Offset, int Brightness, double Time)
{
    public static TrainedSetting From(TrainedFlatExposureSetting setting) =>
        new(setting.Filter, setting.Binning, setting.Gain, setting.Offset, setting.Brightness, setting.Time);
}

/// <summary>The runs of the flat assistant; tests have their own.</summary>
internal interface IFlatRuns
{
    bool IsRunning { get; }

    /// <summary>Why it cannot start, apart from another run; the error is null if it can.</summary>
    (int Status, string Error) Check(FlatRunRequest request);

    (int Status, string Error) Start(FlatRunRequest request, out Task<FlatRunOutcome> ended);

    /// <summary>Whichever runs. It has ended when its outcome is there.</summary>
    void Stop();
}

internal sealed class FlatRuns : IFlatRuns
{
    public bool IsRunning => FlatWizardService.IsRunning;
    public (int Status, string Error) Check(FlatRunRequest request) => FlatWizardService.Check(request);
    public (int Status, string Error) Start(FlatRunRequest request, out Task<FlatRunOutcome> ended) => FlatWizardService.Start(request, out ended);
    public void Stop() => FlatWizardService.Stop();
}

/// <summary>Taking flats, and what NINA has learned from earlier ones.</summary>
/// <param name="refreshTopic">Publishes the state of the run in the topic <c>flats</c>.</param>
internal sealed class FlatsCommands(Mediators nina, Jobs jobs, OtherUsers others, IFlatRuns runs, Func<Task> refreshTopic)
{
    private const string Topic = "flats";
    public const string StartJob = Topic + ".start";

    /// <summary>A whole day of sky flats and their darks.</summary>
    private static readonly TimeSpan RunTimeout = TimeSpan.FromHours(24);

    /// <summary>The exposure is aborted and the light switched off, for which a panel gets 30 seconds.</summary>
    private static readonly TimeSpan CleanUp = TimeSpan.FromMinutes(2);

    private readonly object editing = new();

    private IFlatDeviceSettings Settings => nina.Profile.ActiveProfile.FlatDeviceSettings;

    public CommandResult Start(FlatRunRequest request)
    {
        List<string> uses = [Topic, "camera", "filterwheel", "flatdevice", FlatDeviceCommands.Light];
        // With offsets NINA moves the focuser along
        if (nina.Profile.ActiveProfile.FocuserSettings?.UseFilterWheelOffsets == true) uses.Add("focuser");
        return jobs.Start(new JobPlan(StartJob, uses, job => RunAsync(request, job))
        {
            Timeout = RunTimeout,
            CancelGrace = CleanUp
        }, () =>
        {
            if (nina.Camera.GetInfo()?.Connected != true) return Devices.NotConnected("camera");
            if (runs.IsRunning) return Jobs.Busy(Topic, "Flats are being taken");
            if (runs.Check(request) is { Error: { } reason } refusal) return Refusal(refusal.Status, reason);
            return others.Refuse(Topic, RigDevices.Camera | RigDevices.FilterWheel);
        });
    }

    private static CommandResult Refusal(int status, string reason) =>
        status == 400 ? CommandResult.Failed(400, "request.invalid", reason) : Jobs.Busy(Topic, reason);

    private async Task<object> RunAsync(FlatRunRequest request, JobContext job)
    {
        if (runs.Start(request, out Task<FlatRunOutcome> ended) is { Error: { } refusal }) throw new JobFailedException($"{Topic}.busy", refusal);
        await using CancellationTokenRegistration canceling = job.Token.Register(runs.Stop);
        await refreshTopic().ConfigureAwait(false);
        FlatRunOutcome outcome = await ended.ConfigureAwait(false);
        // So that both tell the end at about the same time
        await refreshTopic().ConfigureAwait(false);

        if (outcome.Error == FlatWizardService.SequenceStarted) throw new JobFailedException($"{Topic}.stoppedBySequence", outcome.Error);
        // Also over the old address or by the shutdown at the end of the night
        if (outcome.Stopped) throw new OperationCanceledException();
        if (outcome.Error != null) throw new JobFailedException($"{Topic}.failed", outcome.Error);
        if (!outcome.IsComplete) throw new JobFailedException($"{Topic}.incomplete", outcome.Problem);
        return new FlatsResult(outcome.RunId);
    }

    /// <summary>Also a run no job knows of, from the old address or from before a restart of this server.</summary>
    public CommandResult Stop()
    {
        jobs.CancelTypes(StartJob);
        runs.Stop();
        return Devices.Done;
    }

    public TrainedSettings ReadTrained() => new(Settings.TrainedFlatExposureSettings.ToArray().Select(TrainedSetting.From).ToArray());

    /// <summary>An empty one at the end.</summary>
    public CommandResult AddTrained()
    {
        return Edit(() =>
        {
            Settings.AddEmptyTrainedExposureSetting();
            return new CommandResult(200, new TrainedSettingResult(Settings.TrainedFlatExposureSettings.Count - 1));
        });
    }

    public CommandResult SetTrained(int index, TrainedSetting values)
    {
        return Edit(() =>
        {
            if (Find(index) is not { } setting) return NoSuchSetting(index);
            setting.Filter = values.Filter;
            setting.Binning = values.Binning;
            setting.Gain = values.Gain;
            setting.Offset = values.Offset;
            setting.Brightness = values.Brightness;
            setting.Time = values.Time;
            return Devices.Done;
        });
    }

    public CommandResult RemoveTrained(int index)
    {
        return Edit(() =>
        {
            if (Find(index) is not { } setting) return NoSuchSetting(index);
            return Settings.RemoveFlatExposureSetting(setting)
                ? Devices.Done
                : CommandResult.Failed(500, $"{Topic}.failed", "NINA has not removed the setting");
        });
    }

    /// <summary>Not while the profile is switched: the change would go into the one that is just being left.</summary>
    private CommandResult Edit(Func<CommandResult> edit)
    {
        lock (editing) return jobs.HoldAsync(Topic + ".trainedSettings", ProfileCommands.Topic, () => Task.FromResult(edit())).GetAwaiter().GetResult();
    }

    private TrainedFlatExposureSetting Find(int index) => Settings.TrainedFlatExposureSettings.ElementAtOrDefault(index);

    private static CommandResult NoSuchSetting(int index) =>
        CommandResult.Failed(409, $"{Topic}.noSuchTrainedSetting", $"There is no trained setting {index}");
}
