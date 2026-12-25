using System.Text.Json.Nodes;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Platform;
using Xunit;

namespace TouchNStars.Tests.V3;

public sealed class PollingSourceTests : IDisposable
{
    private readonly ManualTimeProvider time = new();
    private readonly LiveState state;
    private readonly List<string> log = new();
    private Func<Task<object>> read = () => Task.FromResult<object>("first");
    private int reads;

    public PollingSourceTests() => state = new LiveState(V3Platform.Capabilities, time);

    public void Dispose() => state.Dispose();

    private PollingSource Start()
    {
        var source = new PollingSource("dialogs", () => { reads++; return read(); }, state, log.Add, time);
        source.Start();
        Second();
        return source;
    }

    private void Second() => time.Advance(TimeSpan.FromSeconds(1));

    private JsonNode? Topic => JsonNode.Parse(state.GetStateJson())!["topics"]!["dialogs"];

    /// <summary>On a thread without a context the source goes on within SetResult, so it is through afterwards.</summary>
    private static void Finish(TaskCompletionSource<object> read, object content)
    {
        var thread = new Thread(() => read.SetResult(content));
        thread.Start();
        thread.Join();
    }

    [Fact]
    public void It_follows_the_source()
    {
        using PollingSource source = Start();
        Assert.Equal("first", (string?)Topic);
        read = () => Task.FromResult<object>("second");
        Second();
        Assert.Equal("second", (string?)Topic);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_failure_is_an_error_of_the_topic_and_logged_once_until_it_is_gone(bool synchronous)
    {
        using PollingSource source = Start();
        read = () => synchronous
            ? throw new InvalidOperationException("driver gone")
            : Task.FromException<object>(new InvalidOperationException("driver gone"));
        Second();
        Second();
        ContractFixtures.AssertMatches("topics/dialogs.error.json", Topic!.ToJsonString());
        Assert.Single(log);

        object same = "back";
        read = () => Task.FromResult(same);
        Second();
        Assert.Equal("back", (string?)Topic);
        read = () => throw new InvalidOperationException("driver gone");
        Second();
        Assert.Equal(2, log.Count);

        // The object it had before the failure
        read = () => Task.FromResult(same);
        Second();
        Assert.Equal("back", (string?)Topic);
    }

    [Fact]
    public void A_read_that_hangs_is_not_started_again_and_blocks_nothing()
    {
        var hanging = new TaskCompletionSource<object>();
        read = () => hanging.Task;
        using PollingSource source = Start();
        Second();
        Assert.Equal(1, reads);
        Assert.Null(Topic);

        Finish(hanging, "at last");
        Second();
        Assert.Equal("at last", (string?)Topic);
    }

    [Fact]
    public void Nothing_is_published_after_the_end_not_even_by_a_running_read()
    {
        var running = new TaskCompletionSource<object>();
        PollingSource source = Start();
        read = () => running.Task;
        Second();
        source.Dispose();
        Finish(running, "too late");
        int before = reads;
        Second();
        Assert.Equal("first", (string?)Topic);
        Assert.Equal(before, reads);

        source.Start();
        Second();
        Assert.Equal(before, reads);
    }

    [Fact]
    public void Many_changes_in_a_second_are_one_event_with_the_last_value()
    {
        int value = 0;
        read = () => Task.FromResult<object>(++value);
        using PollingSource source = Start();
        long seq = Seq();
        for (int i = 0; i < 40; i++) time.Advance(TimeSpan.FromMilliseconds(250));
        Assert.InRange(Seq() - seq, 9, 10);

        object last = "last";
        read = () => Task.FromResult(last);
        Second();
        Second();
        Assert.Equal("last", (string?)Topic);
        seq = Seq();
        Second();
        Second();
        Assert.Equal(seq, Seq());

        long Seq() => (long)JsonNode.Parse(state.GetStateJson())!["seq"]!;
    }
}
