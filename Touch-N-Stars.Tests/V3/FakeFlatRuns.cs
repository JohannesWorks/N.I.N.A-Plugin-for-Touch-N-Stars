using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Tests.V3;

/// <summary>The flat assistant without an exposure.</summary>
internal sealed class FakeFlatRuns : IFlatRuns
{
    private TaskCompletionSource<FlatRunOutcome> ended = new();

    public bool IsRunning { get; set; }
    public (int Status, string? Error) Refusal { get; set; } = (200, null);

    /// <summary>What only the start itself finds, such as another run that was faster.</summary>
    public string? StartFails { get; set; }
    public FlatRunRequest? Request { get; private set; }
    public int Stops;

    /// <summary>Whether a stop ends the run at once.</summary>
    public bool StopsAtOnce { get; set; } = true;

    public (int Status, string? Error) Check(FlatRunRequest request) => Refusal;

    public (int Status, string? Error) Start(FlatRunRequest request, out Task<FlatRunOutcome> end)
    {
        Request = request;
        ended = new TaskCompletionSource<FlatRunOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        end = ended.Task;
        if (StartFails != null) return (409, StartFails);
        IsRunning = true;
        return (200, null);
    }

    public void Stop()
    {
        Interlocked.Increment(ref Stops);
        if (StopsAtOnce) End(new FlatRunOutcome("run", true, null, false, null));
    }

    public void End(FlatRunOutcome outcome)
    {
        IsRunning = false;
        ended.TrySetResult(outcome);
    }
}
