using System.ComponentModel;
using System.Text.Json.Nodes;
using TouchNStars.Server.V3.Core;
using Xunit;

namespace TouchNStars.Tests.V3;

public class TopicSourceTests
{
    private sealed class Info
    {
        public int Value { get; set; }
    }

    private sealed class Source(LiveState state, Action<string> logError) : TopicSource<Info>("thing", state, logError)
    {
        public Action OnRegister { get; init; } = () => { };
        public Action OnUnregister { get; init; } = () => { };
        public Func<Info, object> OnRead { get; set; } = info => new { info.Value };
        public int Reads { get; private set; }

        protected override void Register() => OnRegister();
        protected override void Unregister() => OnUnregister();

        protected override object Read(Info info)
        {
            Reads++;
            return OnRead(info);
        }

        public new void Refresh() => base.Refresh();
    }

    private static readonly Dictionary<string, bool> NoCapabilities = new();
    private readonly ManualTimeProvider time = new();
    private readonly List<string> log = new();
    private readonly LiveState state;

    public TopicSourceTests() => state = new LiveState(NoCapabilities, time);

    private string? Topic()
    {
        time.Advance(TimeSpan.FromSeconds(1));
        return JsonNode.Parse(state.GetStateJson())!["topics"]!["thing"]?.ToJsonString();
    }

    [Fact]
    public void A_failed_registration_is_an_error_of_the_topic()
    {
        using var source = new Source(state, log.Add) { OnRegister = () => throw new InvalidOperationException("no handler") };
        source.Start();
        Assert.Equal("""{"error":{"code":"thing.readFailed","message":"no handler"}}""", Topic());
        Assert.Contains("'thing'", Assert.Single(log));

        source.UpdateDeviceInfo(new Info { Value = 1 });
        Assert.Equal("""{"Value":1}""", Topic());
    }

    [Fact]
    public void An_error_is_logged_once_until_it_is_gone()
    {
        using var source = new Source(state, log.Add);
        Func<Info, object> works = source.OnRead;
        for (int round = 1; round <= 2; round++)
        {
            source.OnRead = _ => throw new InvalidOperationException("driver gone");
            for (int i = 0; i < 3; i++) source.UpdateDeviceInfo(new Info());
            Assert.Equal(round, log.Count);
            Assert.Contains("driver gone", Topic());
            source.OnRead = works;
            source.UpdateDeviceInfo(new Info());
            Assert.Equal("""{"Value":0}""", Topic());
        }
    }

    [Fact]
    public void A_refresh_reads_the_last_info_again_but_not_before_there_is_one()
    {
        using var source = new Source(state, log.Add);
        source.Refresh();
        Assert.Equal(0, source.Reads);
        Assert.Null(Topic());

        var info = new Info { Value = 1 };
        source.UpdateDeviceInfo(info);
        info.Value = 2;
        source.Refresh();
        Assert.Equal("""{"Value":2}""", Topic());
    }

    [Fact]
    public void Nothing_is_read_after_the_end()
    {
        int unregistered = 0;
        var source = new Source(state, log.Add) { OnUnregister = () => unregistered++ };
        source.UpdateDeviceInfo(new Info { Value = 1 });
        source.Dispose();
        source.Dispose();
        source.UpdateDeviceInfo(new Info { Value = 2 });
        source.Refresh();
        Assert.Equal(1, unregistered);
        Assert.Equal(1, source.Reads);
        Assert.Equal("""{"Value":1}""", Topic());
    }

    [Fact]
    public void The_end_waits_for_a_running_read_so_that_it_cannot_subscribe_afterwards()
    {
        using var reading = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        bool readFinished = false, finishedBeforeUnregister = false;
        var source = new Source(state, log.Add)
        {
            OnUnregister = () => finishedBeforeUnregister = Volatile.Read(ref readFinished),
            OnRead = _ =>
            {
                reading.Set();
                goOn.Wait(TimeSpan.FromSeconds(20));
                Volatile.Write(ref readFinished, true);
                return new { };
            }
        };
        var nina = new Thread(() => source.UpdateDeviceInfo(new Info())) { IsBackground = true };
        nina.Start();
        Assert.True(reading.Wait(TimeSpan.FromSeconds(20)));
        var stop = new Thread(source.Dispose) { IsBackground = true };
        stop.Start();
        stop.Join(TimeSpan.FromMilliseconds(300)); // without waiting it is through long before
        goOn.Set();
        Assert.True(stop.Join(TimeSpan.FromSeconds(20)) && nina.Join(TimeSpan.FromSeconds(20)));
        Assert.True(finishedBeforeUnregister);
    }

    [Fact]
    public void A_failure_at_the_end_is_logged_and_not_thrown()
    {
        var source = new Source(state, log.Add) { OnUnregister = () => throw new InvalidOperationException("gone already") };
        source.Dispose();
        Assert.Contains("gone already", Assert.Single(log));
    }
}

public class PropertyWatchTests
{
    private sealed class Thing : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public int Subscribers => PropertyChanged?.GetInvocationList().Length ?? 0;
        public void Raise(string? property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }

    [Fact]
    public void Only_the_watched_property_counts_or_a_change_of_everything()
    {
        int changes = 0;
        var thing = new Thing();
        new PropertyWatch("State", () => changes++).Follow(thing);
        thing.Raise("Other");
        Assert.Equal(0, changes);
        thing.Raise("State");
        thing.Raise(null);
        thing.Raise("");
        Assert.Equal(3, changes);
    }

    [Fact]
    public void Only_the_current_object_is_watched_and_only_once()
    {
        var watch = new PropertyWatch("State", () => { });
        var first = new Thing();
        var second = new Thing();
        watch.Follow(first);
        watch.Follow(first);
        Assert.Equal(1, first.Subscribers);
        watch.Follow(second);
        Assert.Equal((0, 1), (first.Subscribers, second.Subscribers));
        watch.Follow(null);
        Assert.Equal(0, second.Subscribers);
    }
}
