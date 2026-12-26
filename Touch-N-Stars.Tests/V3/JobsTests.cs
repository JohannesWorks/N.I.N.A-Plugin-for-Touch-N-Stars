using System.Text.Json.Nodes;
using TouchNStars.Server.V3.Core;
using Xunit;

namespace TouchNStars.Tests.V3;

public sealed class JobsTests : IDisposable
{
    private readonly ManualTimeProvider time = new();
    private readonly List<string> log = new();
    private readonly LiveState state;
    private readonly Jobs jobs;

    public JobsTests()
    {
        state = new LiveState(new Dictionary<string, bool>(), time, session: "b1f0c2d4e6a8");
        jobs = new Jobs(state, message => { lock (log) log.Add(message); }, time);
        jobs.Start();
    }

    public void Dispose()
    {
        jobs.Dispose();
        state.Dispose();
    }

    /// <summary>Work that ends when the test says so.</summary>
    private sealed class Work
    {
        public readonly TaskCompletionSource<object?> End = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<JobContext> Began = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>A driver that does not listen while it is being canceled.</summary>
        public bool Deaf { get; init; }

        public async Task<object?> Run(JobContext context)
        {
            Began.SetResult(context);
            return await (Deaf ? End.Task : End.Task.WaitAsync(context.Token));
        }
    }

    [Fact]
    public async Task What_a_job_waits_for_has_really_returned_however_long_it_takes()
    {
        Work home = new() { Deaf = true }, park = new() { Deaf = true }, closing = new();
        string homeId = Start(Plan("dome.home", home, "dome"));
        string parkId = Start(Plan("dome.park", park, "park"));
        string closeId = Start(Plan("dome.close", closing, "dome.shutter") with { Replaces = ["dome.home"], WaitsFor = ["dome.home", "dome.park"], Timeout = TimeSpan.FromHours(1) });
        await AdvanceUntil(Jobs.CancelGrace, () => Info(homeId).State == JobInfo.Canceled);
        Assert.Equal(JobInfo.Running, Info(parkId).State);
        time.Advance(TimeSpan.FromSeconds(20));
        home.End.SetResult(null);
        time.Advance(TimeSpan.FromMinutes(2));
        await Task.Delay(100);
        Assert.False(closing.Began.Task.IsCompleted);
        park.End.SetException(new InvalidOperationException("driver gone"));
        await closing.Began.Task.WaitAsync(TimeSpan.FromSeconds(5));
        closing.End.SetResult(null);
        await Until(closeId, JobInfo.Succeeded);
    }

    [Fact]
    public async Task What_hangs_after_a_stop_keeps_nobody_waiting_for_ever()
    {
        Work park = new() { Deaf = true }, closing = new();
        string parkId = Start(Plan("dome.park", park, "dome"));
        string closeId = Start(Plan("dome.close", closing, "dome.shutter") with { WaitsFor = ["dome.park"], Timeout = TimeSpan.FromHours(1) });
        await park.Began.Task.WaitAsync(TimeSpan.FromSeconds(5));
        jobs.CancelTypes("dome.park");
        await AdvanceUntil(Jobs.CancelGrace, () => Info(parkId).State == JobInfo.Canceled);
        Assert.False(closing.Began.Task.IsCompleted);
        await AdvanceUntil(Jobs.HangsAfter, () => closing.Began.Task.IsCompleted);
        closing.End.SetResult(null);
        await Until(closeId, JobInfo.Succeeded);
        park.End.SetResult(null);
    }

    [Fact]
    public async Task A_job_that_waits_can_be_canceled()
    {
        Work park = new() { Deaf = true }, closing = new();
        Start(Plan("dome.park", park, "dome"));
        string closeId = Start(Plan("dome.close", closing, "dome.shutter") with { WaitsFor = ["dome.park"] });
        jobs.Cancel(closeId);
        await Until(closeId, JobInfo.Canceled);
        park.End.SetResult(null);
        await Task.Delay(100);
        Assert.False(closing.Began.Task.IsCompleted);
    }

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);

    private static JobPlan Plan(string type, Work work, params string[] uses) =>
        new(type, uses.Length > 0 ? uses : ["focuser"], work.Run!) { Timeout = Limit };

    private string Start(JobPlan plan)
    {
        CommandResult answer = jobs.Start(plan);
        Assert.Equal(202, answer.Status);
        return ((JobStarted)answer.Body).JobId;
    }

    private JobInfo Info(string id) => (JobInfo)jobs.Get(id).Body;

    private Task Until(string id, string expected) => Until(() => Info(id).State == expected);

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 1000 && !condition(); i++) await Task.Delay(5);
        Assert.True(condition(), "Timed out");
    }

    /// <summary>For timers that are only set a moment later on another thread.</summary>
    private async Task AdvanceUntil(TimeSpan by, Func<bool> condition)
    {
        for (int i = 0; i < 1000 && !condition(); i++)
        {
            time.Advance(by / 100);
            await Task.Delay(5);
        }
        Assert.True(condition(), "Timed out");
    }

    private static void AssertRefused(int status, string code, CommandResult answer)
    {
        Assert.Equal(status, answer.Status);
        Assert.Equal(code, ((ErrorInfo)answer.Body).Code);
    }

    /// <summary>What a client sees; it is told at most once a second.</summary>
    private JsonArray Topic()
    {
        time.Advance(LiveState.MinimumChangeInterval);
        return ReadTopic();
    }

    private JsonArray ReadTopic() => JsonNode.Parse(state.GetStateJson())!["topics"]!["jobs"]!.AsArray();

    [Fact]
    public void Without_jobs_the_topic_is_an_empty_list() => Assert.Empty(Topic());

    [Fact]
    public async Task A_job_is_in_the_topic_from_the_beginning_to_the_end()
    {
        var work = new Work();
        string id = Start(Plan("focuser.move", work));
        Assert.Equal("b1f0c2d4e6a8-1", id);
        (await work.Began.Task).Report(new { step = 3, of = 9 });
        ContractFixtures.AssertMatches("topics/jobs.running.json", Topic().ToJsonString());

        time.Advance(TimeSpan.FromSeconds(29));
        work.End.SetResult(new { position = 12500 });
        await Until(id, JobInfo.Succeeded);
        ContractFixtures.AssertMatches("topics/jobs.succeeded.json", Topic().ToJsonString());
    }

    [Fact]
    public async Task What_the_work_throws_is_the_error()
    {
        var known = new Work();
        string id = Start(Plan("filterwheel.changeFilter", known, "filterwheel"));
        time.Advance(TimeSpan.FromSeconds(30));
        known.End.SetException(new JobFailedException("filterwheel.notReached", "The wheel did not get to filter 2"));
        await Until(id, JobInfo.Failed);
        ContractFixtures.AssertMatches("topics/jobs.failed.json", Topic().ToJsonString());

        var driver = new Work();
        id = Start(Plan("dome.open", driver, "dome"));
        driver.End.SetException(new InvalidOperationException("driver gone"));
        await Until(id, JobInfo.Failed);
        Assert.Equal(new ErrorInfo("dome.failed", "driver gone"), Info(id).Error);

        // Also if it throws before it returns a task
        id = Start(new JobPlan("dome.close", ["dome"], _ => throw new InvalidOperationException("at once")) { Timeout = Limit });
        await Until(id, JobInfo.Failed);
        Assert.Equal("at once", Info(id).Error.Message);
        await Until(() => jobs.UserOf("dome") == null);
    }

    [Fact]
    public async Task Canceling_ends_the_work_and_canceling_again_changes_nothing()
    {
        var work = new Work();
        string id = Start(Plan("focuser.move", work));
        await work.Began.Task;
        Assert.Equal(200, jobs.Cancel(id).Status);
        Assert.Equal(200, jobs.Cancel(id).Status);
        await Until(id, JobInfo.Canceled);
        Assert.Null(Info(id).Error);
        ContractFixtures.AssertMatches("topics/jobs.canceled.json", Topic().ToJsonString());
        Assert.Equal(200, jobs.Cancel(id).Status);
        Assert.Equal(JobInfo.Canceled, Info(id).State);
        Assert.Null(jobs.UserOf("focuser"));
    }

    [Fact]
    public async Task A_job_that_was_done_before_the_cancellation_arrived_has_succeeded()
    {
        var work = new Work { Deaf = true };
        string id = Start(Plan("focuser.move", work));
        await work.Began.Task;
        jobs.Cancel(id);
        work.End.SetResult("done");
        await Until(id, JobInfo.Succeeded);
        Assert.Equal("done", Info(id).Result);
    }

    [Fact]
    public async Task A_cancellation_on_the_computer_is_no_failure()
    {
        var work = new Work();
        string id = Start(Plan("focuser.move", work));
        work.End.SetCanceled();
        await Until(id, JobInfo.Canceled);
    }

    [Fact]
    public void A_job_NINA_cannot_stop_refuses_to_be_canceled()
    {
        string id = Start(Plan("camera.rescan", new Work()) with { CanCancel = false });
        AssertRefused(409, "jobs.cannotCancel", jobs.Cancel(id));
        Assert.Equal(JobInfo.Running, Info(id).State);
    }

    [Theory]
    [InlineData("b1f0c2d4e6a8-1")]
    [InlineData("000000000000-1")]
    [InlineData("")]
    public void An_unknown_job_is_not_found(string id)
    {
        AssertRefused(404, "jobs.notFound", jobs.Get(id));
        AssertRefused(404, "jobs.notFound", jobs.Cancel(id));
    }

    [Fact]
    public async Task Work_that_takes_too_long_is_canceled_and_failed()
    {
        var work = new Work();
        string id = Start(Plan("focuser.move", work));
        await work.Began.Task;
        await AdvanceUntil(Limit, () => Info(id).State != JobInfo.Running);
        Assert.Equal(JobInfo.Failed, Info(id).State);
        Assert.Equal(new ErrorInfo("focuser.timeout", "Not done after 5 minutes"), Info(id).Error);
    }

    [Fact]
    public async Task A_driver_that_never_returns_ends_the_job_but_keeps_the_device()
    {
        var work = new Work { Deaf = true };
        string id = Start(Plan("focuser.move", work));
        await work.Began.Task;
        jobs.Cancel(id);
        await Task.Delay(50);
        Assert.Equal(JobInfo.Running, Info(id).State);
        await AdvanceUntil(Jobs.CancelGrace, () => Info(id).State == JobInfo.Canceled);

        AssertRefused(409, "focuser.busy", jobs.Start(Plan("focuser.autofocus", new Work())));
        // Other devices do not mind
        Assert.Equal(202, jobs.Start(Plan("dome.open", new Work(), "dome")).Status);
        // It comes back after all
        work.End.SetResult("late");
        await Until(() => jobs.UserOf("focuser") == null);
        Assert.Null(Info(id).Result);
        Assert.Equal(202, jobs.Start(Plan("focuser.autofocus", new Work())).Status);
    }

    [Fact]
    public async Task A_job_that_cannot_say_whether_its_work_has_ended_is_not_shown_as_canceled()
    {
        var unsure = new ErrorInfo("mount.stopNotConfirmed", "");
        ErrorInfo? now = unsure;
        foreach (string state in new[] { JobInfo.Failed, JobInfo.Canceled })
        {
            var work = new Work { Deaf = true };
            string id = Start(Plan("mount.slew", work, state) with { NotEnded = () => now! });
            await work.Began.Task;
            jobs.Cancel(id);
            await AdvanceUntil(Jobs.CancelGrace, () => Info(id).State != JobInfo.Running);
            Assert.Equal((state, now), (Info(id).State, Info(id).Error));
            work.End.SetResult(null);
            now = null;
        }
    }

    [Fact]
    public async Task Work_that_blocks_its_thread_holds_up_neither_the_answer_nor_the_cancellation()
    {
        using var end = new ManualResetEventSlim();
        string id = Start(new JobPlan("focuser.move", ["focuser"], context =>
        {
            // NINA stops the device within the cancellation, and so may block there as well
            context.Token.Register(() => end.Wait(TimeSpan.FromSeconds(20)));
            end.Wait(TimeSpan.FromSeconds(20));
            return Task.FromResult<object>(null!);
        }) { Timeout = Limit });
        await Task.Delay(50);
        Assert.Equal(200, await Task.Run(() => jobs.Cancel(id).Status).WaitAsync(TimeSpan.FromSeconds(5)));
        end.Set();
        await Until(() => Info(id).State != JobInfo.Running);
    }

    [Fact]
    public async Task Work_that_must_not_be_stopped_just_now_is_only_stopped_by_the_stop_command()
    {
        CommandResult? refusal = CommandResult.Failed(409, "dome.shutterClosing", "");
        var work = new Work();
        string id = Start(Plan("dome.close", work, "dome") with { RefuseCancel = () => refusal! });
        JobContext context = await work.Began.Task;
        AssertRefused(409, "dome.shutterClosing", jobs.Cancel(id));
        Assert.Equal(JobInfo.Running, Info(id).State);

        // Its time is up: the clients are told, the work goes on and keeps the device
        await AdvanceUntil(Limit + Jobs.CancelGrace, () => Info(id).State == JobInfo.Failed);
        Assert.Equal("dome.timeout", Info(id).Error.Code);
        Assert.False(context.Token.IsCancellationRequested);
        Assert.Equal("dome.close", jobs.UserOf("dome"));

        jobs.CancelTypes("dome.close");
        await Until(() => context.Token.IsCancellationRequested && jobs.UserOf("dome") == null);

        refusal = null;
        work = new Work();
        id = Start(Plan("dome.close", work, "dome") with { RefuseCancel = () => refusal! });
        Assert.Equal(200, jobs.Cancel(id).Status);
        await Until(id, JobInfo.Canceled);
    }

    [Fact]
    public async Task A_job_that_cleans_up_gets_the_time_it_needs()
    {
        var work = new Work { Deaf = true };
        string id = Start(Plan("focuser.autofocus", work) with { CancelGrace = TimeSpan.FromMinutes(3) });
        await work.Began.Task;
        jobs.Cancel(id);
        await Task.Delay(50);
        time.Advance(TimeSpan.FromMinutes(2));
        await Task.Delay(50);
        Assert.Equal(JobInfo.Running, Info(id).State);
        work.End.SetException(new OperationCanceledException());
        await Until(id, JobInfo.Canceled);
        Assert.DoesNotContain(log, line => line.Contains("has not returned"));
    }

    [Fact]
    public async Task A_short_call_and_a_job_keep_each_other_away()
    {
        var call = new TaskCompletionSource<CommandResult>();
        Task<CommandResult> held = jobs.HoldAsync("focuser.reverse", "focuser", () => call.Task);
        CommandResult refused = jobs.Start(Plan("focuser.move", new Work()));
        AssertRefused(409, "focuser.busy", refused);
        Assert.Equal("focuser.reverse is running", ((ErrorInfo)refused.Body).Message);
        call.SetException(new InvalidOperationException("driver gone"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => held);

        var work = new Work();
        string id = Start(Plan("focuser.move", work) with { Replaces = ["focuser.move"] });
        AssertRefused(409, "focuser.busy", await jobs.HoldAsync("focuser.reverse", "focuser", () => throw new InvalidOperationException("must not be called")));
        work.End.SetResult(null);
        await Until(id, JobInfo.Succeeded);
    }

    [Fact]
    public async Task Two_jobs_never_use_the_same_device()
    {
        var autofocus = new Work();
        Start(Plan("focuser.autofocus", autofocus, "focuser", "camera"));
        CommandResult refused = jobs.Start(Plan("camera.capture", new Work(), "camera"));
        AssertRefused(409, "camera.busy", refused);
        Assert.Equal("focuser.autofocus is running", ((ErrorInfo)refused.Body).Message);
        Assert.Single(Topic());
        autofocus.End.SetResult(null);
        await Until(() => jobs.UserOf("camera") == null);
        Assert.Equal(202, jobs.Start(Plan("camera.capture", new Work(), "camera")).Status);
    }

    [Fact]
    public async Task Of_many_at_the_same_instant_one_starts()
    {
        using var together = new Barrier(8);
        CommandResult[] answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() =>
        {
            together.SignalAndWait();
            return jobs.Start(Plan("focuser.move", new Work()), () =>
            {
                Thread.Sleep(20);
                return null!;
            });
        }, TaskCreationOptions.LongRunning)));
        Assert.Single(answers, a => a.Status == 202);
        Assert.Equal(7, answers.Count(a => a.Status == 409));
    }

    [Fact]
    public async Task A_newer_job_waits_for_the_real_end_of_the_one_it_replaces()
    {
        var first = new Work { Deaf = true };
        var second = new Work();
        string firstId = Start(Plan("focuser.move", first) with { Replaces = ["focuser.move"] });
        JobContext context = await first.Began.Task;
        string secondId = Start(Plan("focuser.move", second) with { Replaces = ["focuser.move"] });
        await Until(() => context.Token.IsCancellationRequested);
        await Task.Delay(50);
        Assert.False(second.Began.Task.IsCompleted);
        first.End.SetException(new InvalidOperationException("stopped"));
        await second.Began.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(JobInfo.Canceled, Info(firstId).State);
        Assert.Equal(JobInfo.Running, Info(secondId).State);
    }

    [Fact]
    public async Task A_driver_that_hangs_does_not_keep_the_newer_job_from_starting()
    {
        var opening = new Work { Deaf = true };
        var closing = new Work();
        Start(Plan("dome.open", opening, "dome.shutter"));
        await opening.Began.Task;
        Start(Plan("dome.close", closing, "dome.shutter") with { Replaces = ["dome.open"] });
        await AdvanceUntil(Jobs.CancelGrace, () => closing.Began.Task.IsCompleted);
    }

    [Fact]
    public async Task A_job_canceled_while_it_waits_for_the_one_before_never_starts()
    {
        var first = new Work { Deaf = true };
        var second = new Work();
        Start(Plan("focuser.move", first));
        await first.Began.Task;
        string id = Start(Plan("focuser.move", second) with { Replaces = ["focuser.move"] });
        jobs.CancelTypes("focuser.move");
        first.End.SetResult(null);
        await Until(id, JobInfo.Canceled);
        Assert.False(second.Began.Task.IsCompleted);
    }

    [Fact]
    public async Task A_refused_command_leaves_no_job_and_stops_nothing()
    {
        var first = new Work();
        string id = Start(Plan("focuser.move", first));
        JobContext context = await first.Began.Task;
        JobPlan next = Plan("focuser.move", new Work()) with { Replaces = ["focuser.move"] };
        AssertRefused(409, "focuser.notConnected", jobs.Start(next, () => CommandResult.Failed(409, "focuser.notConnected", "")));
        Assert.Throws<InvalidOperationException>(() => jobs.Start(next, () => throw new InvalidOperationException("driver gone")));
        Assert.False(context.Token.IsCancellationRequested);
        Assert.Equal(id, (string?)Assert.Single(Topic())!["id"]);
        first.End.SetResult(null);
        await Until(() => jobs.UserOf("focuser") == null);
    }

    [Fact]
    public async Task Finished_jobs_expire_but_the_last_of_every_type_stays_for_hours()
    {
        string[] moves = [await Finished("focuser.move"), await Finished("focuser.move")];
        string filter = await Finished("filterwheel.changeFilter");
        time.Advance(Jobs.KeepAll - TimeSpan.FromSeconds(31));
        Assert.Equal(3, Topic().Count);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal([moves[1], filter], Topic().Select(job => (string)job!["id"]!));
        AssertRefused(404, "jobs.notFound", jobs.Get(moves[0]));
        time.Advance(Jobs.KeepLast - TimeSpan.FromMinutes(5));
        Assert.Equal(2, Topic().Count);
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(Topic());
    }

    [Fact]
    public async Task Many_jobs_in_a_short_time_do_not_pile_up()
    {
        for (int i = 0; i < Jobs.MaximumOthers + 20; i++) await Finished("switch.set");
        Assert.Equal(Jobs.MaximumOthers + 1, Topic().Count);
        Assert.Equal($"b1f0c2d4e6a8-{Jobs.MaximumOthers + 20}", (string)Topic().Last()!["id"]!);
    }

    [Fact]
    public async Task A_running_job_never_expires()
    {
        var work = new Work();
        string id = Start(Plan("focuser.move", work) with { Timeout = TimeSpan.FromDays(3) });
        await work.Began.Task;
        time.Advance(TimeSpan.FromDays(2));
        Assert.Equal(JobInfo.Running, Info(id).State);
    }

    [Fact]
    public async Task Closing_the_server_does_not_stop_the_work()
    {
        var work = new Work();
        string id = Start(Plan("dome.close", work, "dome"));
        JobContext context = await work.Began.Task;
        jobs.Dispose();
        await Task.Delay(50);
        Assert.False(context.Token.IsCancellationRequested);
        work.End.SetResult(null);
        await Until(id, JobInfo.Succeeded);
    }

    private async Task<string> Finished(string type)
    {
        string id = Start(new JobPlan(type, [type], _ => Task.FromResult<object>(null!)) { Timeout = Limit });
        await Until(id, JobInfo.Succeeded);
        return id;
    }
}
