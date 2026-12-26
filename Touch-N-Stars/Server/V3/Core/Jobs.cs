using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace TouchNStars.Server.V3.Core;

/// <summary>A job as the topic <c>jobs</c> shows it.</summary>
internal sealed record JobInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("startedAt")] DateTime StartedAt)
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Canceled = "canceled";

    [JsonPropertyName("endedAt")] public DateTime? EndedAt { get; init; }
    [JsonPropertyName("progress")] public object Progress { get; init; }
    [JsonPropertyName("result")] public object Result { get; init; }
    [JsonPropertyName("error")] public ErrorInfo Error { get; init; }
}

/// <summary>What a command answers when it goes on as a job.</summary>
internal sealed record JobStarted([property: JsonPropertyName("jobId")] string JobId);

/// <summary>Ends a job as failed with a code of the contract.</summary>
internal sealed class JobFailedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    /// <summary>For a cancellation that did not work: otherwise a job that was told to stop always ends as canceled.</summary>
    public bool NotStopped { get; init; }
}

/// <summary>What the work of a job gets.</summary>
internal sealed class JobContext(CancellationToken token, Action<object> report)
{
    /// <summary>Canceled by a client, by a stop, by a newer job or after the timeout.</summary>
    public CancellationToken Token { get; } = token;

    /// <param name="progress">Serialized later on another thread, so it must not change any more.</param>
    public void Report(object progress) => report(progress);
}

/// <summary>A command that takes longer than an answer may.</summary>
/// <param name="Type">The area and the command, such as <c>focuser.move</c>. The area is the first part of its error codes.</param>
/// <param name="Uses">What nobody else may use meanwhile, usually the topics of the devices.</param>
/// <param name="Work">Returns the result or null. May block; whatever it throws ends the job as failed.</param>
internal sealed record JobPlan(string Type, IReadOnlyCollection<string> Uses, Func<JobContext, Task<object>> Work)
{
    /// <summary>Far above what the work ever needs: it only is to end at all.</summary>
    public required TimeSpan Timeout { get; init; }

    /// <summary>Running jobs of these types make way for this one instead of keeping it from starting.</summary>
    public IReadOnlyCollection<string> Replaces { get; init; } = [];

    /// <summary>
    /// The work begins only when running jobs of these types have really returned, however they ended and however long it
    /// takes, or <see cref="Jobs.HangsAfter"/> after they were stopped. They do not keep the job from starting, whatever they use, and are only canceled if it also replaces them.
    /// </summary>
    public IReadOnlyCollection<string> WaitsFor { get; init; } = [];

    /// <summary>The same for jobs of these types that were told to stop: this one follows instead of being refused.</summary>
    public IReadOnlyCollection<string> WaitsForEnding { get; init; } = [];

    /// <summary>False if NINA has no way to stop the work.</summary>
    public bool CanCancel { get; init; } = true;

    /// <summary>
    /// Why the work must not be stopped at this moment, null if it may. Not asked for the stop command of the device, nor
    /// for a newer job, which has checked it itself.
    /// </summary>
    public Func<CommandResult> RefuseCancel { get; init; }

    /// <summary>When the time is up only the job ends, and the work goes on without it. Whoever cancels it still ends both.</summary>
    public bool GoesOnAfterTimeout { get; init; }

    /// <summary>How long the work may take to end after it was canceled before the job ends without it.</summary>
    public TimeSpan CancelGrace { get; init; } = Jobs.CancelGrace;

    /// <summary>What the clients are told if it was canceled, or its time was up, and has not ended by then; null, or without this, the usual.</summary>
    public Func<ErrorInfo> NotEnded { get; init; }

    public string Area => Type[..Type.IndexOf('.')];
}

/// <summary>
/// The topic <c>jobs</c>: commands that go on when the client is gone. A job ends for the clients in any case, also if a
/// driver never returns; until it does, nothing else may use the device.
/// </summary>
internal sealed class Jobs(LiveState state, Action<string> logWarning, TimeProvider time = null) : ITopicSource
{
    /// <summary>How long a driver may take to react to being canceled before the job ends without it.</summary>
    public static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(10);

    /// <summary>What was stopped this long ago and has not returned keeps nobody waiting any more: a roof has to close.</summary>
    public static readonly TimeSpan HangsAfter = TimeSpan.FromMinutes(1);

    /// <summary>Every finished job stays this long, so that nobody who follows it misses the end.</summary>
    public static readonly TimeSpan KeepAll = TimeSpan.FromMinutes(2);

    /// <summary>The last one of every type stays this long, for an app that was closed.</summary>
    public static readonly TimeSpan KeepLast = TimeSpan.FromHours(12);

    /// <summary>Of those that are not the last one of their type.</summary>
    public const int MaximumOthers = 50;

    private static readonly TimeSpan ExpiryInterval = TimeSpan.FromSeconds(30);

    private enum Stop
    {
        No,
        Canceled,
        TimedOut
    }

    private sealed class Job(JobPlan plan)
    {
        public JobPlan Plan { get; } = plan;

        /// <summary>Null as long as it is not known whether the job may start.</summary>
        public JobInfo Info;
        public Stop Stop;
        public long EndedAt;
        public readonly CancellationTokenSource Cancellation = new();

        /// <summary>Set together with <see cref="Stop"/>.</summary>
        public readonly TaskCompletionSource Stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The work has really returned.</summary>
        public readonly TaskCompletionSource Returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly List<Job> jobs = new();

    /// <summary>Jobs that use their devices, also those that have ended while a driver is still at work.</summary>
    private readonly List<Job> atWork = new();
    private ITimer expiry;
    private int lastNumber;
    private bool disposed;

    public void Start()
    {
        lock (gate)
        {
            if (disposed) return;
            expiry = time.CreateTimer(_ => Expire(), null, ExpiryInterval, ExpiryInterval);
            Publish();
        }
    }

    /// <summary>
    /// Only the list ends. What was started goes on: stopping a dome that closes would be worse than not hearing of it.
    /// </summary>
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            expiry?.Dispose();
        }
    }

    /// <summary>Starts a job and answers at once.</summary>
    /// <param name="refuse">
    /// Checks the device while nobody else can start anything with it. Null if the job may start, otherwise the answer.
    /// </param>
    public CommandResult Start(JobPlan plan, Func<CommandResult> refuse = null)
    {
        var job = new Job(plan);
        Job[] others, awaited;
        lock (gate)
        {
            awaited = atWork.Where(other => plan.WaitsFor.Contains(other.Plan.Type)
                || (other.Stop != Stop.No && plan.WaitsForEnding.Contains(other.Plan.Type))).ToArray();
            others = UsersOf(plan).Except(awaited).ToArray();
            if (others.FirstOrDefault(other => !plan.Replaces.Contains(other.Plan.Type)) is { } inTheWay) return Busy(plan, inTheWay);
            atWork.Add(job);
        }

        CommandResult refusal;
        try
        {
            refusal = refuse?.Invoke();
        }
        catch
        {
            Release(job);
            throw;
        }
        if (refusal != null)
        {
            Release(job);
            return refusal;
        }

        lock (gate)
        {
            // With the session in front an id of before a restart never means a job of today
            job.Info = new JobInfo($"{state.Session}-{++lastNumber}", plan.Type, JobInfo.Running, Now);
            jobs.Add(job);
            Publish();
        }
        foreach (Job other in others.Concat(awaited.Where(other => plan.Replaces.Contains(other.Plan.Type)))) RequestStop(other, Stop.Canceled);
        _ = RunAsync(job, others, awaited);
        return new CommandResult(202, new JobStarted(job.Info.Id));
    }

    /// <summary>
    /// Keeps the jobs away from a device during a short call to its driver, and the call away from the jobs. A driver that
    /// hangs keeps the device until it returns.
    /// </summary>
    /// <param name="type">Named like the type of a job, for whoever finds the device in use.</param>
    public async Task<CommandResult> HoldAsync(string type, string used, Func<Task<CommandResult>> call)
    {
        var job = new Job(new JobPlan(type, [used], null) { Timeout = Timeout.InfiniteTimeSpan });
        lock (gate)
        {
            if (UsersOf(job.Plan).FirstOrDefault() is { } inTheWay) return Busy(job.Plan, inTheWay);
            atWork.Add(job);
        }
        try
        {
            return await call().ConfigureAwait(false);
        }
        finally
        {
            Release(job);
        }
    }

    private Job[] UsersOf(JobPlan plan) => atWork.Where(other => other.Plan.Uses.Intersect(plan.Uses).Any()).ToArray();

    private static CommandResult Busy(JobPlan plan, Job inTheWay) => Busy(plan.Area, inTheWay.Info is null or { State: JobInfo.Running }
        ? $"{inTheWay.Plan.Type} is running"
        : $"The driver is still busy with {inTheWay.Plan.Type}");

    public static CommandResult Busy(string area, string message) => CommandResult.Failed(409, $"{area}.busy", message);

    public CommandResult Get(string id)
    {
        lock (gate)
        {
            return Find(id) is { } job ? new CommandResult(200, job.Info) : NotFound();
        }
    }

    /// <summary>Asks a job to end. It is over when the topic says so.</summary>
    public CommandResult Cancel(string id)
    {
        Job job;
        bool isRunning;
        lock (gate)
        {
            job = Find(id);
            if (job == null) return NotFound();
            isRunning = job.Info.State == JobInfo.Running && job.Stop == Stop.No;
        }
        if (isRunning)
        {
            if (!job.Plan.CanCancel) return CommandResult.Failed(409, "jobs.cannotCancel", $"NINA cannot stop {job.Plan.Type}");
            if (job.Plan.RefuseCancel?.Invoke() is { } refusal) return refusal;
        }
        RequestStop(job, Stop.Canceled);
        return new CommandResult(200, new { });
    }

    /// <summary>For the stop command of a device. Returns at once, whatever the drivers do.</summary>
    public void CancelTypes(params string[] types)
    {
        Job[] running;
        lock (gate) running = atWork.Where(job => types.Contains(job.Plan.Type)).ToArray();
        foreach (Job job in running)
        {
            RequestStop(job, Stop.Canceled);
            // Also one whose time was up when it must not be stopped
            _ = CancelAsync(job);
        }
    }

    /// <summary>The first running job that uses this, null if there is none.</summary>
    public string UserOf(string used, string except = null)
    {
        lock (gate) return atWork.FirstOrDefault(job => job.Plan.Uses.Contains(used) && job.Plan.Type != except)?.Plan.Type;
    }

    /// <summary>Ends when the work of those that are at work now has returned.</summary>
    public Task Returned(params string[] types)
    {
        lock (gate) return Task.WhenAll(atWork.Where(job => types.Contains(job.Plan.Type)).Select(job => job.Returned.Task).ToArray());
    }

    public bool IsAtWork(string type)
    {
        lock (gate) return atWork.Any(job => job.Plan.Type == type);
    }

    /// <summary>At work and not told to stop.</summary>
    public bool IsRunning(string type)
    {
        lock (gate) return atWork.Any(job => job.Plan.Type == type && job.Stop == Stop.No);
    }

    /// <summary>The first one that has not ended for the clients, null if there is none.</summary>
    public string Running(string except)
    {
        lock (gate) return atWork.FirstOrDefault(job => job.Plan.Type != except && job.Info is null or { State: JobInfo.Running })?.Plan.Type;
    }

    private static CommandResult NotFound() =>
        CommandResult.Failed(404, "jobs.notFound", "There is no such job, or it ended too long ago");

    private Job Find(string id) => jobs.Find(job => job.Info.Id == id);

    private void Release(Job job)
    {
        lock (gate) atWork.Remove(job);
        job.Returned.TrySetResult();
    }

    private void RequestStop(Job job, Stop reason)
    {
        if (TryMarkStopped(job, reason)) _ = CancelAsync(job);
    }

    private bool TryMarkStopped(Job job, Stop reason)
    {
        lock (gate)
        {
            if (job.Stop != Stop.No || job.Info is { State: not JobInfo.Running }) return false;
            job.Stop = reason;
        }
        job.Stopping.SetResult();
        return true;
    }

    /// <summary>The clients are told in any case. Work that must not be stopped just now goes on without them.</summary>
    private void TimeIsUp(Job job)
    {
        bool mayStop = !job.Plan.GoesOnAfterTimeout && job.Plan.RefuseCancel?.Invoke() == null;
        if (TryMarkStopped(job, Stop.TimedOut) && mayStop) _ = CancelAsync(job);
    }

    /// <summary>NINA stops the device within the cancellation, so a driver that hangs may block it.</summary>
    private async Task CancelAsync(Job job)
    {
        try
        {
            await job.Cancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logWarning($"v3: canceling {job.Plan.Type} failed: {ex}");
        }
    }

    private async Task RunAsync(Job job, Job[] replaced, Job[] awaited)
    {
        await using ITimer timeout = time.CreateTimer(_ => TimeIsUp(job), null, job.Plan.Timeout, Timeout.InfiniteTimeSpan);
        var context = new JobContext(job.Cancellation.Token, progress => Report(job, progress));
        Task<object> work = Task.Run(async () =>
        {
            await Task.WhenAll(awaited.Select(ReturnedOrHangs)).WaitAsync(context.Token).ConfigureAwait(false);
            // The end of the other one stops the device; that must not hit this one. A driver that hangs does not
            // keep it from starting: the other one may be the opening and this one the closing of a roof.
            if (replaced.Length > 0)
            {
                await Task.WhenAny(Task.WhenAll(replaced.Select(other => other.Returned.Task)), Task.Delay(CancelGrace, time)).ConfigureAwait(false);
            }
            context.Token.ThrowIfCancellationRequested();
            return await job.Plan.Work(context).ConfigureAwait(false);
        });

        bool returned = await Task.WhenAny(work, GraceIsOver(job)).ConfigureAwait(false) == work;
        if (!returned)
        {
            ErrorInfo notEnded = job.Stop is Stop.Canceled or Stop.TimedOut ? job.Plan.NotEnded?.Invoke() : null;
            End(job, null, notEnded == null ? null : new JobFailedException(notEnded.Code, notEnded.Message) { NotStopped = true }, released: false);
            logWarning($"v3: {job.Plan.Type} was ended, but the driver has not returned");
        }
        object result = null;
        Exception failure = null;
        try
        {
            result = await work.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        if (returned) End(job, result, failure, released: true);
        Release(job);
    }

    private async Task ReturnedOrHangs(Job job)
    {
        if (await Task.WhenAny(job.Returned.Task, job.Stopping.Task).ConfigureAwait(false) == job.Returned.Task) return;
        await Task.WhenAny(job.Returned.Task, Task.Delay(HangsAfter, time)).ConfigureAwait(false);
    }

    private async Task GraceIsOver(Job job)
    {
        await job.Stopping.Task.ConfigureAwait(false);
        await Task.Delay(job.Plan.CancelGrace, time).ConfigureAwait(false);
    }

    private void Report(Job job, object progress)
    {
        lock (gate)
        {
            if (job.Info.State != JobInfo.Running) return;
            job.Info = job.Info with { Progress = progress };
            Publish();
        }
    }

    /// <param name="released">Whether the device is free again; a client that sees the end may start the next job at once.</param>
    private void End(Job job, object result, Exception failure, bool released)
    {
        lock (gate)
        {
            (string state, ErrorInfo error) = Outcome(job, succeeded: released && failure == null, failure);
            job.Info = job.Info with { State = state, EndedAt = Now, Progress = null, Result = result, Error = error };
            job.EndedAt = time.GetTimestamp();
            if (released) atWork.Remove(job);
            RemoveExpired();
            Publish();
        }
        // No error: on PINS every ERROR in the log can sound the alarm
        if (failure is not (null or OperationCanceledException))
        {
            logWarning($"v3: {job.Plan.Type} failed: {(failure is JobFailedException ? failure.Message : failure)}");
        }
    }

    private static (string State, ErrorInfo Error) Outcome(Job job, bool succeeded, Exception failure)
    {
        string area = job.Plan.Area;
        // It may have been done before the cancellation arrived
        if (succeeded) return (JobInfo.Succeeded, null);
        if (failure is JobFailedException { NotStopped: true } notStopped) return (JobInfo.Failed, new ErrorInfo(notStopped.Code, notStopped.Message));
        // Whatever a driver says once it was told to stop
        if (job.Stop == Stop.Canceled) return (JobInfo.Canceled, null);
        if (job.Stop == Stop.TimedOut)
        {
            return (JobInfo.Failed, new ErrorInfo($"{area}.timeout", $"Not done after {job.Plan.Timeout.TotalMinutes:0.#} minutes"));
        }
        return failure switch
        {
            // On the computer
            OperationCanceledException => (JobInfo.Canceled, null),
            JobFailedException known => (JobInfo.Failed, new ErrorInfo(known.Code, known.Message)),
            TimeoutException => (JobInfo.Failed, new ErrorInfo($"{area}.timeout", failure.Message)),
            _ => (JobInfo.Failed, new ErrorInfo($"{area}.failed", failure.Message))
        };
    }

    private void Expire()
    {
        lock (gate)
        {
            if (!disposed && RemoveExpired()) Publish();
        }
    }

    private bool RemoveExpired()
    {
        // The newest first
        Job[] finished = jobs.Where(job => job.Info.State != JobInfo.Running).OrderBy(job => job.EndedAt).Reverse().ToArray();
        var types = new HashSet<string>();
        int others = 0, removed = 0;
        foreach (Job job in finished)
        {
            TimeSpan age = time.GetElapsedTime(job.EndedAt);
            bool keep = types.Add(job.Plan.Type) ? age < KeepLast : age < KeepAll && ++others <= MaximumOthers;
            if (keep) continue;
            jobs.Remove(job);
            removed++;
        }
        return removed > 0;
    }

    /// <summary>Within the lock, so that a newer list is never overtaken by an older one.</summary>
    private void Publish()
    {
        if (!disposed) state.Set("jobs", jobs.Select(job => job.Info).ToArray());
    }

    private DateTime Now => time.GetUtcNow().UtcDateTime;
}
