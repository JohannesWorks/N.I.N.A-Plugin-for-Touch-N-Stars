using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using NINA.Equipment.Interfaces;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Platform;

namespace TouchNStars.Server.V3.Domains;

internal sealed record PositionResult([property: JsonPropertyName("position")] double Position);

/// <summary>Moving the focuser and starting an autofocus.</summary>
internal sealed class FocuserCommands(
    Mediators nina, Jobs jobs, DriverCalls drivers, AutofocusStarter autofocus, OtherUsers others, Func<AutofocusReport> readReport)
{
    private const string Topic = "focuser";
    public const string MoveJob = Topic + ".move";
    public const string AutofocusJob = Topic + ".autofocus";

    /// <summary>NINA itself gives up after 10 minutes.</summary>
    private static readonly TimeSpan MoveTimeout = TimeSpan.FromMinutes(11);

    /// <summary>Autofocus has a timeout of its own in the profile, but starts again several times.</summary>
    private static readonly TimeSpan AutofocusTimeout = TimeSpan.FromHours(1);

    /// <summary>NINA looks once a second whether the focuser stands, and sends it on its way again if it is not there yet.</summary>
    private static readonly TimeSpan SentOnAfter = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan LookInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>How often it has to stand in a row: right after the halt a driver may not have noticed yet.</summary>
    private const int LooksAtRest = 3;

    private const int ReportAttempts = 5;

    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(100);

    private bool IsConnected => nina.Focuser.GetInfo()?.Connected == true;

    /// <summary>A newer target replaces the one before.</summary>
    public CommandResult Move(int position) => jobs.Start(
        new JobPlan(MoveJob, [Topic], job => MoveAsync(position, job)) { Timeout = MoveTimeout, Replaces = [MoveJob] },
        () => IsConnected ? others.Refuse(Topic, RigDevices.Focuser) : Devices.NotConnected(Topic));

    private async Task<object> MoveAsync(int position, JobContext job)
    {
        int reached = await Devices.WhileConnected(Topic, () => IsConnected, () => nina.Focuser.MoveFocuser(position, job.Token)).ConfigureAwait(false);
        job.Token.ThrowIfCancellationRequested();
        // What NINA returns when it has given up
        if (reached < 0) throw new JobFailedException($"{Topic}.notReached", $"The focuser did not get to {position}");
        return new PositionResult(reached);
    }

    /// <summary>
    /// Halts the focuser whoever moves it, and ends a move of the app and one started by hand in NINA. Everybody else in
    /// NINA only sends it on its way again, and nobody can keep them from it here, so then the answer says so.
    /// </summary>
    public Task<CommandResult> StopAsync()
    {
        bool isOurs = jobs.IsAtWork(MoveJob);
        jobs.CancelTypes(MoveJob);
        return drivers.RunAsync(Topic, async () =>
        {
            if (!IsConnected || nina.Focuser.GetDevice() is not IFocuser focuser) return Devices.NotConnected(Topic);
            Task halting = Task.Run(focuser.Halt);
            try
            {
                // Halts nothing itself, but ends the loop behind NINA's own buttons. Also if the driver hangs or fails
                NinaViewModel.Execute(nina.Focuser, "HaltFocuserCommand");
            }
            finally
            {
                await halting.ConfigureAwait(false);
            }
            int stands = 0;
            bool restarted = false;
            for (int looks = (int)(SentOnAfter / LookInterval); looks > 0; looks--)
            {
                await Task.Delay(LookInterval).ConfigureAwait(false);
                bool moves = focuser.IsMoving;
                // On its way again; it may even be there before we have stopped looking
                if (restarted = moves && stands > 0) break;
                stands = moves ? 0 : stands + 1;
                // Nobody sends it on its way again if only we have moved it
                if (stands == LooksAtRest && isOurs) break;
            }
            // Also if a newer command of ours has moved it on
            if (jobs.IsRunning(MoveJob) || (stands > 0 && !restarted)) return Devices.Done;
            return Jobs.Busy(Topic, jobs.UserOf(Topic, except: MoveJob) is { } other
                ? $"{other} moves the focuser again; cancel that job"
                : "The focuser still moves: it cannot be halted, or something else in NINA sends it on its way again");
        }, urgent: true);
    }

    public CommandResult StartAutofocus() => jobs.Start(
        new JobPlan(AutofocusJob, [Topic, "camera", "filterwheel", "rotator"], AutofocusAsync) { Timeout = AutofocusTimeout, CancelGrace = AutofocusStarter.CleanUp }, () =>
        {
            if (!IsConnected) return Devices.NotConnected(Topic);
            if (nina.Camera.GetInfo()?.Connected != true) return Devices.NotConnected("camera");
            return others.Refuse(Topic, RigDevices.Camera | RigDevices.Focuser | RigDevices.FilterWheel) ?? autofocus.CheckCamera();
        });

    private async Task<object> AutofocusAsync(JobContext job)
    {
        if (await autofocus.RunAsync(job).ConfigureAwait(false)) return null;
        job.Token.ThrowIfCancellationRequested();
        throw new JobFailedException($"{Topic}.autofocusFailed", "The autofocus ended without a result; lastRun of the topic autofocus says why");
    }

    /// <summary>The newest report of an autofocus. One that was canceled has none, so it can be of a run before the last one.</summary>
    public async Task<CommandResult> ReadLastReportAsync()
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return readReport() is { } report
                    ? new CommandResult(200, report)
                    : CommandResult.Failed(404, $"{Topic}.noReport", "There is no report of an autofocus");
            }
            catch (Exception ex) when (ex is IOException or JsonException && attempt < ReportAttempts)
            {
                // NINA is just writing it
                await Task.Delay(ReportInterval).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                return CommandResult.Failed(500, $"{Topic}.failed", $"The report of the last autofocus could not be read: {ex.Message}");
            }
        }
    }

    public Task<CommandResult> SetReverseAsync(bool enabled) => SetAsync("reverse", "reverse its direction", () => V3Platform.SetReverse(nina.Focuser, enabled));

    public Task<CommandResult> SetMaxStepAsync(int maxStep) => SetAsync("maxStep", "change its last step", () => V3Platform.SetMaxStep(nina.Focuser, maxStep));

    /// <param name="set">False if the focuser cannot do it.</param>
    private Task<CommandResult> SetAsync(string command, string what, Func<bool> set) => drivers.RunAsync(Topic, () => jobs.HoldAsync($"{Topic}.{command}", Topic, () =>
        Task.FromResult(!IsConnected ? Devices.NotConnected(Topic)
            : others.Refuse(Topic, RigDevices.Focuser) ?? (set() ? Devices.Done : Devices.NotSupported(Topic, what)))));
}
