using System.Text.Json.Nodes;
using NINA.Equipment.Equipment.MyTelescope;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using TouchNStars.Server.V3.Integrations;
using TouchNStars.Server.V3.Integrations.Tppa;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>Moves a clock by hand until something has happened.</summary>
internal static class ManualClock
{
    public static async Task<T> Drive<T>(this ManualTimeProvider time, Task<T> task, TimeSpan? within = null)
    {
        await time.Until(() => task.IsCompleted, within);
        return await task;
    }

    /// <param name="within">On the clock.</param>
    public static async Task Until(this ManualTimeProvider time, Func<bool> condition, TimeSpan? within = null, TimeSpan? by = null)
    {
        TimeSpan step = by ?? TimeSpan.FromMilliseconds(250);
        for (TimeSpan passed = TimeSpan.Zero; passed <= (within ?? TimeSpan.FromMinutes(3)); passed += step)
        {
            // Whoever waits on this clock has to begin before it moves on
            for (int i = 0; i < 3; i++)
            {
                if (condition()) return;
                await Task.Delay(1);
            }
            time.Advance(step);
        }
        Assert.True(condition(), "Has not happened in time");
    }

    public static Task Pass(this ManualTimeProvider time, TimeSpan duration)
    {
        long begin = time.GetTimestamp();
        return time.Until(() => time.GetElapsedTime(begin) >= duration, duration * 2, duration / 40);
    }
}

/// <summary>The alignment with its time limits, against NINA's own broker and a TPPA that misbehaves.</summary>
[Collection(HostCollection.Name)]
public sealed class TppaCommandTests : IAsyncLifetime
{
    private static readonly TppaSettings Settings = new() { ExposureTime = 2.5 };

    private readonly ManualTimeProvider time = new();
    private readonly List<string> log = new();
    private readonly FakeRig rig = new();
    private readonly FakeTppa tppa;
    private readonly FakeAssemblies installed = new() { [FakeAssemblies.Tppa] = "2.2.7.0" };
    private readonly LiveState state;
    private Jobs jobs = null!;
    private TppaSource source = null!;
    private TppaCommands commands = null!;
    private bool sequenceRuns, isSteered;
    private string? busyReason;
    private Action? whileChecking;

    public TppaCommandTests()
    {
        rig.Camera.Info.IsExposing = false;
        rig.Mount.Info.AtPark = rig.Mount.Info.Slewing = false;
        tppa = new FakeTppa(rig.Broker);
        state = new LiveState(new Dictionary<string, bool>(), time, session: "b1f0c2d4e6a8");
        StartServer();
    }

    /// <summary>Also a second time, as after a restart of the plugin's web server.</summary>
    private void StartServer()
    {
        jobs = new Jobs(state, Log, time);
        jobs.Start();
        var plugin = new TppaPlugin(rig.Broker, installed.Find);
        source = new TppaSource(plugin, rig.Broker, () => sequenceRuns, state, Log, time);
        source.Start();
        commands = new TppaCommands(rig.Mediators, plugin, source, jobs, new OtherUsers(_ => busyReason, () => false),
            new CameraBlock("tppa", rig.Camera.Mediator, () => sequenceRuns), () => sequenceRuns, () =>
            {
                whileChecking?.Invoke();
                return isSteered;
            }, Log, time);
    }

    private void Log(string message)
    {
        lock (log) log.Add(message);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        // What is still running would be there for the next test too
        tppa.IgnoresStops = 0;
        tppa.End("CREATED");
        StoppableWork.PolarAlignment.Stop();
        await time.Until(() => !StoppableWork.PolarAlignment.IsRunning);
        source.Dispose();
        jobs.Dispose();
        state.Dispose();
    }

    private async Task<string> Start(TppaSettings? settings = null)
    {
        CommandResult answer = await time.Drive(commands.StartAsync(settings ?? Settings));
        Assert.True(answer.Status == 202, ContractJson.Serialize(answer.Body));
        return ((JobStarted)answer.Body).JobId;
    }

    private async Task<string> StartRunning()
    {
        string id = await Start();
        await time.Until(() => source.Topic.State == TppaTopic.Running);
        return id;
    }

    private JobInfo Job(string id) => (JobInfo)jobs.Get(id).Body;

    private async Task<JobInfo> Ended(string id, TimeSpan? within = null)
    {
        await time.Until(() => Job(id).State != JobInfo.Running, within);
        return Job(id);
    }

    private static void AssertError(CommandResult answer, int status, string code)
    {
        Assert.True(status == answer.Status, ContractJson.Serialize(answer.Body));
        Assert.Equal(code, ((ErrorInfo)answer.Body).Code);
    }

    private string[] Commands
    {
        get
        {
            lock (tppa.Commands) return tppa.Commands.ToArray();
        }
    }

    [Fact]
    public async Task It_runs_until_TPPA_ends_by_itself()
    {
        string id = await StartRunning();
        await tppa.Measure(0.25, -0.125, 0.2795);
        await time.Pass(TimeSpan.FromHours(1));
        Assert.Equal(JobInfo.Running, Job(id).State);
        tppa.End("SKIPPED");
        JobInfo job = await Ended(id);
        Assert.Equal(JobInfo.Succeeded, job.State);
        Assert.Equal(0.2795, ((TppaMeasurement)job.Result).TotalError);
        Assert.Equal(TppaTopic.Finished, source.Topic.Result);
        Assert.Equal(["Start"], Commands);
    }

    [Fact]
    public async Task Stopped_at_the_computer_it_is_canceled()
    {
        string id = await StartRunning();
        tppa.End("CREATED");
        Assert.Equal(JobInfo.Canceled, (await Ended(id)).State);
        Assert.Equal(TppaTopic.Stopped, source.Topic.Result);
    }

    [Theory]
    [InlineData("tppa.failed")]
    [InlineData("tppa.refused", "No location has been set")]
    public async Task What_TPPA_gives_up_has_failed(string code, params string[] issues)
    {
        string id = await StartRunning();
        tppa.End("FAILED", issues);
        JobInfo job = await Ended(id);
        Assert.Equal((JobInfo.Failed, code), (job.State, job.Error.Code));
        Assert.Equal(TppaTopic.Failed, source.Topic.Result);
    }

    [Fact]
    public async Task What_NINA_refuses_without_a_word_is_an_error()
    {
        tppa.Refuses = ["Telescope cannot move primary axis. This is required for the automated slews around the right ascension axis!"];
        JobInfo job = await Ended(await Start(), TimeSpan.FromSeconds(3));
        ContractFixtures.AssertMatches("errors/tppa.refused.json", ContractJson.Serialize(job.Error));
    }

    [Fact]
    public async Task A_start_nobody_takes_ends_after_the_time_limit()
    {
        tppa.IgnoresStart = true;
        string id = await Start();
        await time.Pass(TppaCommands.StartLimit - TimeSpan.FromSeconds(2));
        Assert.Equal(JobInfo.Running, Job(id).State);
        ContractFixtures.AssertMatches("errors/tppa.notStarted.json", ContractJson.Serialize((await Ended(id, TimeSpan.FromSeconds(5))).Error));
        // Never on its own
        Assert.Equal(["Start"], Commands);
    }

    [Fact]
    public async Task An_answer_that_comes_late_is_still_a_start()
    {
        var begins = new TaskCompletionSource();
        tppa.Begins = begins.Task;
        string id = await Start();
        await time.Pass(TppaCommands.StartLimit / 2);
        begins.SetResult();
        await time.Until(() => source.Topic.State == TppaTopic.Running);
        Assert.Equal(JobInfo.Running, Job(id).State);
    }

    [Fact]
    public async Task An_answer_that_comes_too_late_does_not_move_the_mount()
    {
        var begins = new TaskCompletionSource();
        tppa.Begins = begins.Task;
        string id = await Start();
        ContractFixtures.AssertMatches("errors/tppa.notResponding.json", ContractJson.Serialize((await Ended(id)).Error));
        AssertError(await time.Drive(commands.StartAsync(Settings)), 500, "tppa.notResponding");
        begins.SetResult();
        await time.Until(() => Commands is ["Start", "Stop"] && !tppa.Command.Running);
        await time.Until(() => log.Any(line => line.Contains("was stopped")));
    }

    [Fact]
    public async Task A_stop_during_the_start_ends_it_for_certain()
    {
        var begins = new TaskCompletionSource();
        tppa.Begins = begins.Task;
        string id = await Start();
        await time.Until(() => Commands.Contains("Start"));
        Task<CommandResult> stop = commands.StopAsync();
        await time.Pass(TimeSpan.FromSeconds(3));
        Assert.False(stop.IsCompleted);
        begins.SetResult();
        Assert.Equal(200, (await time.Drive(stop)).Status);
        Assert.False(tppa.Command.Running);
        Assert.Equal(JobInfo.Canceled, (await Ended(id)).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stopping_ends_it_whoever_has_started_it(bool isOurs)
    {
        string? id = isOurs ? await StartRunning() : null;
        if (!isOurs)
        {
            tppa.Run();
            await time.Until(() => source.Topic.State == TppaTopic.Running);
        }
        Assert.Equal(200, (await time.Drive(commands.StopAsync())).Status);
        Assert.False(tppa.Command.Running);
        Assert.Equal((TppaTopic.Idle, TppaTopic.Stopped), (source.Topic.State, source.Topic.Result));
        if (id != null) Assert.Equal(JobInfo.Canceled, (await Ended(id)).State);
        // Once more does nothing
        Assert.Equal(200, (await time.Drive(commands.StopAsync())).Status);
    }

    [Fact]
    public async Task A_stop_that_does_not_work_says_so()
    {
        tppa.IgnoresStops = int.MaxValue;
        string id = await StartRunning();
        CommandResult answer = await time.Drive(commands.StopAsync(), TppaCommands.AnswerLimit + TimeSpan.FromSeconds(3));
        Assert.Equal(500, answer.Status);
        ContractFixtures.AssertMatches("errors/tppa.notStopped.json", ContractJson.Serialize(answer.Body));
        Assert.Equal(JobInfo.Running, Job(id).State);
        JobInfo job = await Ended(id);
        Assert.Equal((JobInfo.Failed, "tppa.notStopped"), (job.State, job.Error.Code));
        // It has got the pause as well, and stands before the next picture if nothing else
        Assert.Equal(TppaTopic.Pausing, source.Topic.State);
        AssertError(await time.Drive(commands.StartAsync(Settings)), 409, "tppa.busy");
    }

    [Fact]
    public async Task A_stop_is_sent_until_it_works()
    {
        tppa.IgnoresStops = 3;
        string id = await StartRunning();
        jobs.Cancel(id);
        Assert.Equal(JobInfo.Canceled, (await Ended(id)).State);
        Assert.False(tppa.Command.Running);
    }

    [Fact]
    public async Task While_it_waits_for_the_user_to_turn_the_mount_a_stop_works_too()
    {
        tppa.WaitsForTheUser = true;
        string id = await StartRunning();
        Assert.Equal(200, (await time.Drive(commands.StopAsync(), TppaCommands.AnswerLimit)).Status);
        Assert.Equal(JobInfo.Canceled, (await Ended(id)).State);

        // And the shutdown at the end of the night, which sends it only once
        tppa.Run();
        using var mediators = new MediatorsScope(rig.Broker);
        RigActivity activity = Assert.Single(new MediatorSecureObservatoryRig().RunningActivities(), activity => activity.Name == ActivityNames.PolarAlignment);
        await activity.Stop();
        await time.Until(() => !tppa.Command.Running);
    }

    [Theory]
    [InlineData("ManualMode")]
    [InlineData("StartFromCurrentPosition")]
    public async Task A_TPPA_that_does_not_take_where_the_mount_moves_is_stopped(string knows)
    {
        tppa.Knows = [knows];
        string id = await Start(Settings with { ManualMode = true, StartFromCurrentPosition = true });
        JobInfo job = await Ended(id);
        Assert.Equal((JobInfo.Failed, "tppa.failed"), (job.State, job.Error.Code));
        Assert.False(tppa.Command.Running);
    }

    [Fact]
    public async Task A_message_that_cannot_be_read_does_not_disturb_the_alignment()
    {
        await StartRunning();
        await tppa.Measure(new Unreadable());
        await tppa.Measure(new Unreadable());
        await tppa.Measure(1, 1, 1);
        await time.Until(() => source.Topic.Last?.Number == 1);
        Assert.Single(log, line => line.Contains("cannot be read"));
    }

    private sealed class Unreadable
    {
        public double AzimuthError => throw new InvalidOperationException("changed");
    }

    [Fact]
    public async Task The_shutdown_stops_it_also_while_it_starts()
    {
        var begins = new TaskCompletionSource();
        tppa.Begins = begins.Task;
        string id = await Start();
        await time.Until(() => StoppableWork.PolarAlignment.IsRunning);
        using var mediators = new MediatorsScope(rig.Broker);
        RigActivity activity = Assert.Single(new MediatorSecureObservatoryRig().RunningActivities(), activity => activity.Name == ActivityNames.PolarAlignment);
        await activity.Stop();
        begins.SetResult();
        Assert.Equal(JobInfo.Canceled, (await Ended(id)).State);
        Assert.False(activity.IsRunning());
    }

    [Fact]
    public async Task The_shutdown_and_all_others_see_one_that_was_started_at_the_computer()
    {
        using var mediators = new MediatorsScope(rig.Broker);
        Assert.Null(ImagingActivity.BusyReason(RigDevices.Mount));
        tppa.Run();
        Assert.Contains(ActivityNames.PolarAlignment, ImagingActivity.BusyReason(RigDevices.Mount));
        Assert.Contains(ActivityNames.PolarAlignment, ImagingActivity.BusyReason(RigDevices.Camera));
        Assert.Null(ImagingActivity.BusyReason(RigDevices.FlatPanel));
        RigActivity activity = Assert.Single(new MediatorSecureObservatoryRig().RunningActivities(), other => other.Name == ActivityNames.PolarAlignment);
        await activity.Stop();
        await time.Until(() => !activity.IsRunning());
        Assert.Null(ImagingActivity.BusyReason(RigDevices.Mount));
    }

    [Fact]
    public async Task While_TPPA_cannot_be_asked_nobody_believes_that_it_has_ended()
    {
        string id = await StartRunning();
        using var hangs = new ManualResetEventSlim();
        tppa.Command.Asked = () =>
        {
            hangs.Wait(TimeSpan.FromSeconds(60));
            return tppa.Command.Running;
        };
        await time.Pass(TimeSpan.FromSeconds(30));
        Assert.Equal(JobInfo.Running, Job(id).State);
        AssertError(await time.Drive(commands.StopAsync()), 500, "tppa.notResponding");
        // The stop has got through
        Assert.False(tppa.Command.Running);
        tppa.Command.Asked = null;
        hangs.Set();
        Assert.Equal(JobInfo.Canceled, (await Ended(id)).State);
    }

    public static TheoryData<string, string> Refusals => new()
    {
        { "camera", "camera.notConnected" }, { "mount", "mount.notConnected" }, { "parked", "mount.parked" }, { "slewing", "mount.slewing" },
        { "sequence", "tppa.busy" }, { "steered", "tppa.busy" }, { "others", "tppa.busy" }, { "exposing", "tppa.busy" }, { "block", "tppa.busy" },
        { "job", "tppa.busy" }, { "running", "tppa.busy" }, { "wheel", "filterwheel.notConnected" }, { "filter", "filterwheel.noSuchFilter" }
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task The_mount_does_not_move_when_it_must_not(string what, string code)
    {
        TppaSettings settings = Settings;
        switch (what)
        {
            case "camera": rig.Camera.Info.Connected = false; break;
            case "mount": rig.Mount.Info.Connected = false; break;
            case "parked": rig.Mount.Info.AtPark = true; break;
            case "slewing": rig.Mount.Info.Slewing = true; break;
            case "sequence": sequenceRuns = true; break;
            case "steered": isSteered = true; break;
            case "others": busyReason = "The end-of-night shutdown is running"; break;
            case "exposing": rig.Camera.Info.IsExposing = true; break;
            case "block": rig.Camera.CaptureBlock = "flats"; break;
            case "job": jobs.Start(new JobPlan("guider.start", ["guider"], _ => new TaskCompletionSource<object>().Task) { Timeout = TimeSpan.FromHours(1) }); break;
            case "running": tppa.Run(); break;
            case "wheel": settings = Settings with { Filter = "L" }; rig.FilterWheel.Info.Connected = false; break;
            case "filter": settings = Settings with { Filter = "Red" }; break;
        }
        AssertError(await time.Drive(commands.StartAsync(settings)), 409, code);
        Assert.Empty(Commands);
    }

    /// <summary>TPPA would forget how to stop the first one.</summary>
    [Fact]
    public async Task Started_at_the_computer_in_the_last_moment_it_is_not_started_twice()
    {
        whileChecking = tppa.Run;
        JobInfo job = await Ended(await Start());
        Assert.Equal("tppa.busy", job.Error.Code);
        Assert.Empty(Commands);
        Assert.True(tppa.Command.Running);
    }

    [Fact]
    public async Task Only_by_hand_it_needs_no_mount()
    {
        rig.Mount.Info = new TelescopeInfo();
        await Start(Settings with { ManualMode = true, Filter = "Ha" });
        await time.Until(() => tppa.StartContent != null);
        // TPPA looks for exactly these types
        object content = tppa.StartContent!;
        object? Value(string name) => content.GetType().GetProperty(name)!.GetValue(content);
        Assert.Equal((true, 2.5, "Ha"), ((bool)Value("ManualMode")!, (double)Value("ExposureTime")!, (string)Value("Filter")!));
        Assert.Null(Value("Gain"));
    }

    [Fact]
    public async Task Pausing_reaches_it_and_the_topic_tells_when_it_stands()
    {
        AssertError(await time.Drive(commands.PauseAsync()), 409, "tppa.notRunning");
        await StartRunning();
        Assert.Equal(200, (await time.Drive(commands.PauseAsync())).Status);
        await time.Until(() => source.Topic.State == TppaTopic.Pausing);
        await tppa.Say("Paused");
        await time.Until(() => source.Topic.State == TppaTopic.Paused);
        await time.Pass(TimeSpan.FromHours(1));
        Assert.Equal(TppaTopic.Paused, source.Topic.State);
        Assert.Equal(200, (await time.Drive(commands.ResumeAsync())).Status);
        await tppa.Say("");
        await time.Until(() => source.Topic is { State: TppaTopic.Running, Status: null });
        Assert.Equal(["Start", "Pause", "Resume"], Commands);
    }

    [Theory]
    [InlineData(null, "plugin.notInstalled")]
    [InlineData("9.9.0.0", "plugin.incompatible")]
    public async Task Without_TPPA_every_command_says_so(string? version, string code)
    {
        installed.Clear();
        if (version != null) installed[FakeAssemblies.Tppa] = version;
        tppa.Leave();
        Func<Task<CommandResult>>[] all = [() => commands.StartAsync(Settings), commands.StopAsync, commands.PauseAsync, commands.ResumeAsync];
        foreach (Func<Task<CommandResult>> command in all)
        {
            CommandResult answer = await time.Drive(command());
            Assert.Equal(501, answer.Status);
            ContractFixtures.AssertMatches($"errors/{code}.json", ContractJson.Serialize(answer.Body));
        }
        // What we know of it may be wrong
        Assert.Equal(["Stop"], Commands);
        await time.Until(() => source.Topic.State == TppaTopic.NotAvailable);
    }

    [Fact]
    public async Task After_a_restart_of_the_plugin_it_is_still_known_and_can_be_stopped()
    {
        await StartRunning();
        source.Dispose();
        jobs.Dispose();
        StartServer();
        await time.Until(() => source.Topic.State == TppaTopic.Running);
        AssertError(await time.Drive(commands.StartAsync(Settings)), 409, "tppa.busy");
        Assert.Equal(200, (await time.Drive(commands.StopAsync())).Status);
        Assert.False(tppa.Command.Running);
    }

    [Fact]
    public async Task The_instruction_of_a_sequence_is_seen_but_ends_with_the_sequence()
    {
        Guid id = Guid.NewGuid();
        // Without a sequence these are the last words of something that is over
        await tppa.Say("Solving", of: id);
        await time.Pass(TimeSpan.FromSeconds(2));
        Assert.Equal((TppaTopic.Idle, null), (source.Topic.State, source.Topic.StartedAt));

        sequenceRuns = true;
        await tppa.Say("Solving", of: id);
        await time.Pass(TimeSpan.FromSeconds(2));
        Assert.Equal(TppaTopic.Idle, source.Topic.State);
        tppa.InSequence.Status = "RUNNING";
        await time.Until(() => source.Topic.State == TppaTopic.Running);
        await tppa.Say("Solving", 0.5, id);
        await time.Until(() => source.Topic is { State: TppaTopic.Running, InSequence: true, Progress: 0.5 });
        ContractFixtures.AssertMatches("errors/tppa.inSequence.json", ContractJson.Serialize((await time.Drive(commands.StopAsync())).Body));
        Assert.Equal(200, (await time.Drive(commands.PauseAsync())).Status);
        await time.Until(() => source.Topic.State == TppaTopic.Pausing);
        await tppa.Say("Paused", of: id);
        await time.Pass(TimeSpan.FromHours(1));
        Assert.Equal(TppaTopic.Paused, source.Topic.State);
        Assert.Equal(200, (await time.Drive(commands.ResumeAsync())).Status);
        // Silent for long, it is still at work
        await time.Pass(TimeSpan.FromHours(1));
        Assert.Equal(TppaTopic.Running, source.Topic.State);
        // Skipped while it was paused, which TPPA does not tell
        await time.Drive(commands.PauseAsync());
        await tppa.Say("Paused", of: id);
        tppa.InSequence.Status = "SKIPPED";
        await time.Until(() => source.Topic is { State: TppaTopic.Idle, Result: null }, TimeSpan.FromSeconds(5));
        tppa.InSequence.IsPausing = false;
        tppa.InSequence.Status = "RUNNING";
        await time.Until(() => source.Topic is { State: TppaTopic.Running, InSequence: true });
        sequenceRuns = false;
        await time.Until(() => source.Topic.State == TppaTopic.Idle);
        tppa.InSequence.Status = "CREATED";
    }

    [Fact]
    public async Task The_topic_matches_the_fixtures()
    {
        await AssertTopic("tppa.idle");
        tppa.Run();
        await time.Until(() => source.Topic.State == TppaTopic.Running);
        await tppa.Measure(1, 1, 1);
        await tppa.Measure(0.25, -0.125, 0.2795);
        await tppa.Say("Solving image", 0.5);
        await AssertTopic("tppa.running");
        tppa.Alignment.IsPausing = true;
        await tppa.Measure(new
        {
            AzimuthError = 0.25, AltitudeError = -0.125, TotalError = 0.2795, AlignmentTolerance = 1.0, InitialErrorLarge = true, InitialErrorHuge = false,
            DeclinationSpreadLarge = false, DeclinationSpreadArcsec = 12.5, NearEastWest = false, DistanceToEastWest = double.NaN
        });
        await tppa.Say("Paused");
        await AssertTopic("tppa.paused");
        // It begins anew with an empty hand
        tppa.End("FINISHED");
        await time.Until(() => source.Topic.State == TppaTopic.Idle);
        tppa.Run();
        await time.Until(() => source.Topic is { State: TppaTopic.Running, Last: null, Result: null });
        await tppa.Measure(1, 1, 1);
        await tppa.Measure(0.25, -0.125, 0.2795);
        tppa.End("FINISHED");
        await AssertTopic("tppa.finished");
    }

    private async Task AssertTopic(string name)
    {
        JsonNode fixture = ContractFixtures.Read($"topics/{name}.json");
        string json = "";
        try
        {
            await time.Until(() => JsonNode.DeepEquals(fixture, JsonNode.Parse(json = Comparable(source.Topic, fixture))), TimeSpan.FromSeconds(5));
        }
        catch (Xunit.Sdk.TrueException)
        {
            Assert.Fail($"{name}: {json}");
        }
    }

    /// <summary>With the times and, as a pause comes with a measurement of its own here, the number of the fixture.</summary>
    private static string Comparable(TppaTopic topic, JsonNode fixture)
    {
        JsonNode node = JsonNode.Parse(ContractJson.Serialize(topic))!;
        foreach (string time in (string[])["startedAt", "endedAt"])
        {
            if (node[time] != null) node[time] = fixture[time]?.DeepClone();
        }
        if (node["last"] is { } last)
        {
            last["date"] = fixture["last"]?["date"]?.DeepClone();
            if (last["InitialErrorLarge"] != null) last["number"] = (int)last["number"]! - 1;
        }
        return node.ToJsonString();
    }
}
