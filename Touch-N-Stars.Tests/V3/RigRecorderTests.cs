using System.Reflection;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Image.Interfaces;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using TouchNStars.Server.V3.Platform;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>The history of the rig without a server, and what it is made of.</summary>
public sealed class RigRecorderTests
{
    private readonly FakeRig rig = new();
    private readonly FakeNinaLog log = new();
    private readonly ManualTimeProvider time = new();
    private readonly List<string> warnings = new();

    private string[] Names(RigRecorder recorder) => recorder.Events.After(0).Entries.Select(e => e.Event).ToArray();

    [Fact]
    public void It_waits_until_NINA_is_ready()
    {
        rig.Guider.HasHandler = false;
        rig.Mount.RegisterFails = true;
        using var recorder = new RigRecorder(rig.Mediators, log, warnings.Add, time);
        recorder.Start();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((0, 0), (rig.GuideStepSubscribers, rig.Mount.ConsumerCount));
        rig.Guider.HasHandler = true;
        rig.Mount.RegisterFails = false;
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal((1, 1, 1), (rig.GuideStepSubscribers, rig.Mount.ConsumerCount, rig.Focuser.ConsumerCount));
        Assert.Empty(warnings);
    }

    /// <summary>A handler of another type is accepted by NINA, and then the ninaAPI cannot subscribe and is not loaded.</summary>
    [Fact]
    public void Every_event_of_the_mount_gets_a_handler_of_its_own_type()
    {
        using var recorder = new RigRecorder(rig.Mediators, log, warnings.Add, time);
        recorder.Start();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(["Connected", "Disconnected", "Parked", "Unparked", "BeforeMeridianFlip", "AfterMeridianFlip", "Slewed"], InterfaceFake.EventsOf(rig.Mount.Mediator));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void It_lets_go_of_everything(bool fails)
    {
        var recorder = new RigRecorder(rig.Mediators, log, warnings.Add, time);
        recorder.Start();
        time.Advance(TimeSpan.FromSeconds(1));
        rig.UnsubscribingFails = fails;
        recorder.Dispose();
        recorder.Dispose();
        Assert.Equal((fails ? 1 : 0, 0, 0, 0), (rig.GuideStepSubscribers, rig.Mount.ConsumerCount, rig.Guider.ConsumerCount, log.Listeners));
        Assert.Equal(fails ? 1 : 0, warnings.Count);
    }

    [Fact]
    public void A_lost_connection_is_not_the_end_of_a_slew()
    {
        using var recorder = new RigRecorder(rig.Mediators, log, warnings.Add, time);
        recorder.Start();
        time.Advance(TimeSpan.FromSeconds(1));
        int before = Names(recorder).Length;
        rig.Mount.Use(false);
        rig.Mount.Broadcast();
        rig.Guider.Use(false);
        rig.Guider.Broadcast();
        Assert.Equal(before, Names(recorder).Length);
        rig.Guider.Use(true);
        rig.Guider.Broadcast();
        Assert.Equal("GUIDER-STATE", Names(recorder)[^1]);
    }

    [Fact]
    public void The_history_keeps_the_newest()
    {
        var history = new History<long>(10);
        for (int i = 0; i < 100; i++) history.Add(id => id);
        Assert.Equal(Enumerable.Range(91, 10).Select(i => (long)i), history.After(0).Entries);
        Assert.Equal([99L, 100L], history.After(98).Entries);
        Assert.Empty(history.After(100).Entries);
        // A number of an earlier session; the client sees the other session
        Assert.Empty(history.After(5000).Entries);
        Assert.Equal(10, history.After(100).Count);
    }

    private static string[] FromLog(params string[] messages)
    {
        var found = new List<string>();
        var events = new LogEvents((name, _) => found.Add(name));
        foreach (string message in messages) events.Logged($"2026-12-25T21:30:15.5000|INFO|ImageSolver.cs|Solve|61|{message}");
        return found.ToArray();
    }

    [Fact]
    public void Every_solve_has_one_result_also_with_blind_failover()
    {
        const string parameters = "Platesolving with parameters: FocalLength: 500 BlindFailoverEnabled: True";
        Assert.Equal(["PLATESOLVE-START", "PLATESOLVE-SUCCESS"], FromLog($"{parameters} Reference Coordinates RA: 1", "Platesolve successful: x"));
        Assert.Equal(["PLATESOLVE-START", "PLATESOLVE-FAILED", "PLATESOLVE-START", "PLATESOLVE-SUCCESS"],
            FromLog($"{parameters} Reference Coordinates RA: 1", parameters, "Platesolve successful: x", "Platesolve successful: x"));
        Assert.Equal(["PLATESOLVE-START", "PLATESOLVE-FAILED"], FromLog(parameters, "Platesolve failed"));
    }

    [Fact]
    public void Other_lines_are_nothing()
    {
        Assert.Equal(["MOUNT-CENTER", "ERROR-PLATESOLVE", "ERROR-AF"],
            FromLog("Starting Category: Telescope, Item: Center, Coordinates", "ASTAP - Plate solve failed. No stars", "Autofocus failed to run", "Something | else"));
        var found = new List<string>();
        var events = new LogEvents((name, _) => found.Add(name));
        events.Logged("   at NINA.Something()");
        events.Logged("no date|INFO|a|b|1|Platesolve failed");
        events.Logged("2026-12-25T21:30:15.5000|DEBUG|a|b|1|Platesolve failed");
        Assert.Empty(found);
    }

    [Fact]
    public async Task A_refresh_waits_for_a_read_and_then_reads_again()
    {
        using var state = new LiveState(V3Platform.Capabilities);
        int reads = 0;
        var first = new TaskCompletionSource<object>();
        using var source = new PollingSource("flats", () => ++reads == 1 ? first.Task : Task.FromResult<object>("new"), state, warnings.Add, time);
        source.Start();
        time.Advance(TimeSpan.FromMilliseconds(1));
        Task refresh = source.RefreshAsync();
        Assert.False(refresh.IsCompleted);
        first.SetResult("old");
        await refresh;
        Assert.Equal(2, reads);
        await RigApi.Until(() => state.GetStateJson().Contains("\"new\""));
    }

    /// <summary>Otherwise a job would find itself in the list of the shutdown and refuse to run.</summary>
    [Fact]
    public async Task Work_the_shutdown_stops_is_in_its_list_only_while_it_runs()
    {
        Assert.DoesNotContain(new MediatorSecureObservatoryRig().RunningActivities(), activity => activity.Name == ActivityNames.CoverOpening);
        var stopped = new TaskCompletionSource();
        Task<object?> work = StoppableWork.CoverOpening.RunAsync<object?>(default, async token =>
        {
            await using CancellationTokenRegistration _ = token.Register(stopped.SetResult);
            await stopped.Task;
            return null;
        });
        RigActivity listed = Assert.Single(new MediatorSecureObservatoryRig().RunningActivities(), activity => activity.Name == ActivityNames.CoverOpening);
        await listed.Stop();
        await work;
        Assert.False(StoppableWork.CoverOpening.IsRunning);
        StoppableWork.CoverOpening.Stop();
    }
}

/// <summary>The flat assistant itself: how it tells the end of a run.</summary>
[Collection(MediatorsCollection.Name)]
public sealed class FlatRunOutcomeTests : IDisposable
{
    private readonly Dictionary<FieldInfo, object?> before = typeof(FlatWizardService).GetFields(BindingFlags.Static | BindingFlags.NonPublic)
        .Where(field => !field.IsInitOnly && !field.IsLiteral).ToDictionary(field => field, field => field.GetValue(null));

    /// <summary>The last run stays in the topic, which would surprise other tests.</summary>
    public void Dispose()
    {
        foreach ((FieldInfo field, object? value) in before) field.SetValue(null, value);
    }

    private static FlatRunRequest Request() => new() { Mode = "AutoExposure", Filters = [new FlatRunFilterConfig { FilterId = 0, Count = 1 }] };

    private static MediatorsScope Rig(FakeRig rig, params object[] others)
    {
        rig.Camera.Info.IsExposing = false;
        return new MediatorsScope([rig.Camera.Mediator, rig.FilterWheel.Mediator, rig.FlatDevice.Mediator, rig.Profile, rig.Images.Mediator, rig.Focuser.Mediator, .. others]);
    }

    [Fact]
    public async Task A_filter_that_fails_makes_the_run_incomplete()
    {
        using MediatorsScope scope = Rig(new FakeRig());
        (int status, string error) = FlatWizardService.Start(Request(), out Task<FlatRunOutcome> ended);
        Assert.True(status == 200, error);
        FlatRunOutcome outcome = await ended.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(FlatWizardService.IsRunning);
        Assert.False(outcome.Stopped || outcome.IsComplete);
        Assert.True(outcome.Error != null || outcome.Problem.StartsWith("L: "), outcome.ToString());
    }

    [Fact]
    public async Task A_stopped_run_says_so_and_a_second_one_is_refused()
    {
        var rig = new FakeRig();
        // NINA refuses the flat without it, and the run would be over before the stop
        rig.Profiles.Active.ImageFileSettings.FilePath = Path.GetTempPath();
        var exposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var imaging = InterfaceFake.Create<IImagingMediator>((method, args) =>
            method.Name != "CaptureImage" ? null : Wait(args!.OfType<CancellationToken>().Single()));
        using MediatorsScope scope = Rig(rig, imaging);
        (int status, string error) = FlatWizardService.Start(Request(), out Task<FlatRunOutcome> ended);
        Assert.True(status == 200, error);
        Assert.Null(FlatWizardService.Check(Request()).Error);
        Assert.Equal(409, FlatWizardService.Start(Request(), out Task<FlatRunOutcome> second).StatusCode);
        Assert.Null(second);
        await Task.WhenAny(exposing.Task, ended).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(ended.IsCompleted, ended.IsCompleted ? (await ended).ToString() : null);
        FlatWizardService.Stop();
        Assert.True((await ended.WaitAsync(TimeSpan.FromSeconds(30))).Stopped);

        async Task<IExposureData> Wait(CancellationToken token)
        {
            exposing.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return null!;
        }
    }
}
