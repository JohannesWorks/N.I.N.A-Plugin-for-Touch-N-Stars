using TouchNStars.Server.V3.Core;
using Xunit;

namespace TouchNStars.Tests.V3;

public class RequestLogTests
{
    private readonly List<string> log = new();
    private readonly RequestLog requests;
    private int runs;

    public RequestLogTests() => requests = new RequestLog(log.Add);

    private Task<CommandResult> Run(string requestId, string command = "press") => requests.RunOnce(requestId, command, () =>
        Task.FromResult(new CommandResult(200, Interlocked.Increment(ref runs))));

    [Fact]
    public async Task A_repetition_gets_the_first_result()
    {
        Assert.Equal(1, (await Run("a")).Body);
        Assert.Equal(1, (await Run("a")).Body);
        Assert.Equal(2, (await Run("b")).Body);
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task A_repetition_waits_while_the_first_one_runs()
    {
        var running = new TaskCompletionSource<CommandResult>();
        Task<CommandResult> first = requests.RunOnce("a", "press", () => running.Task);
        Task<CommandResult> second = Run("a");
        await Task.Delay(50);
        Assert.False(second.IsCompleted);
        running.SetResult(new CommandResult(200, "done"));
        Assert.Equal("done", (await first).Body);
        Assert.Equal("done", (await second).Body);
        Assert.Equal(0, runs);
    }

    [Fact]
    public async Task An_error_is_repeated_and_not_tried_again()
    {
        Func<Task<CommandResult>> fail = () =>
        {
            runs++;
            throw new InvalidOperationException("driver gone");
        };
        await requests.RunOnce("a", "press", fail);
        CommandResult result = await requests.RunOnce("a", "press", fail);
        Assert.Equal(500, result.Status);
        ContractFixtures.AssertMatches("errors/server.unexpected.json", ContractJson.Serialize(result.Body));
        Assert.Equal(1, runs);
        Assert.Single(log);
    }

    [Fact]
    public async Task A_requestId_belongs_to_one_command()
    {
        await Run("a", "press yes");
        CommandResult result = await Run("a", "press no");
        Assert.Equal(400, result.Status);
        Assert.Equal("request.invalid", ((ErrorInfo)result.Body).Code);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task Only_the_oldest_ones_are_forgotten()
    {
        for (int i = 0; i <= RequestLog.Capacity; i++) await Run(i.ToString());
        await Run("1");
        Assert.Equal(RequestLog.Capacity + 1, runs);
        await Run("0");
        Assert.Equal(RequestLog.Capacity + 2, runs);
    }

    [Fact]
    public async Task A_command_that_blocks_its_thread_does_not_hold_up_the_others()
    {
        using var end = new ManualResetEventSlim();
        using var began = new ManualResetEventSlim();
        Task<CommandResult> blocked = Task.Run(() => requests.RunOnce("a", "press", () =>
        {
            began.Set();
            end.Wait(TimeSpan.FromSeconds(20));
            return Task.FromResult(new CommandResult(200, "late"));
        }));
        Assert.True(began.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(200, (await Task.Run(() => Run("b")).WaitAsync(TimeSpan.FromSeconds(5))).Status);
        end.Set();
        Assert.Equal("late", (await blocked).Body);
    }
}
