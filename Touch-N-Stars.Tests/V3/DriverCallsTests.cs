using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

public sealed class DriverCallsTests
{
    private readonly ManualTimeProvider time = new();
    private readonly List<string> log = new();

    [Fact]
    public async Task A_driver_that_hangs_is_given_up_and_only_a_stop_is_tried_again()
    {
        var calls = new DriverCalls(log.Add, time);
        using var end = new ManualResetEventSlim();
        Task<CommandResult> hanging = calls.RunAsync("focuser", () =>
        {
            end.Wait(TimeSpan.FromSeconds(60));
            return Devices.Done;
        });
        for (int i = 0; i < 200 && !hanging.IsCompleted; i++)
        {
            time.Advance(DriverCalls.Limit / 10);
            await Task.Delay(5);
        }
        CommandResult answer = await hanging.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(500, answer.Status);
        ContractFixtures.AssertMatches("errors/focuser.notResponding.json", ContractJson.Serialize(answer.Body));

        int others = 0;
        Func<Task<CommandResult>> count = () =>
        {
            Interlocked.Increment(ref others);
            return Task.FromResult(Devices.Done);
        };
        Assert.Equal(500, (await calls.RunAsync("focuser", count)).Status);
        Assert.Equal(0, others);
        Assert.Equal(200, (await calls.RunAsync("focuser", count, urgent: true)).Status);
        Assert.Equal(200, (await calls.RunAsync("rotator", count)).Status);
        end.Set();
        for (int i = 0; i < 200 && (await calls.RunAsync("focuser", count)).Status != 200; i++) await Task.Delay(5);
        Assert.Equal(200, (await calls.RunAsync("focuser", count)).Status);
        Assert.Single(log);
    }
}
