using NINA.Equipment.Interfaces;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>What may happen to the dome in which situation, as a table.</summary>
public sealed class DomeInterlockTests
{
    private const string Closing = "shutterClosing", NotOpen = "shutterNotOpen";
    private const string? Allowed = null;

    //          shutter as the dome says                    job      open     close    turn     follow on off      cancel
    [Theory]
    [InlineData(nameof(ShutterState.ShutterOpen), "", Allowed, Allowed, Allowed, Allowed, Allowed, Allowed)]
    [InlineData(nameof(ShutterState.ShutterClosed), "", Allowed, Allowed, Allowed, NotOpen, Allowed, Allowed)]
    [InlineData(nameof(ShutterState.ShutterError), "", Allowed, Allowed, Allowed, NotOpen, Allowed, Allowed)]
    [InlineData(nameof(ShutterState.ShutterOpening), "", Allowed, Allowed, Allowed, NotOpen, Allowed, Allowed)]
    // Somebody in NINA closes it
    [InlineData(nameof(ShutterState.ShutterClosing), "", Closing, Allowed, Closing, Closing, Closing, Closing)]
    // Told to close, but nothing moves yet
    [InlineData(nameof(ShutterState.ShutterOpen), "close sent", Closing, Allowed, Closing, Closing, Closing, Closing)]
    [InlineData(nameof(ShutterState.ShutterOpen), "close", Closing, Allowed, Closing, Closing, Closing, Closing)]
    [InlineData(nameof(ShutterState.ShutterClosing), "close", Closing, Allowed, Closing, Closing, Closing, Closing)]
    // Not sent yet: it may just have begun to open
    [InlineData(nameof(ShutterState.ShutterClosed), "close", Closing, Allowed, Closing, Closing, Closing, Closing)]
    // Closed already, NINA only waits for the settle time
    [InlineData(nameof(ShutterState.ShutterClosed), "close sent", Allowed, Allowed, Allowed, NotOpen, Allowed, Allowed)]
    // Closes at the end. An opening and other motions are kept from it by the jobs
    [InlineData(nameof(ShutterState.ShutterOpen), "park", Allowed, Allowed, Allowed, Closing, Closing, Closing)]
    [InlineData(nameof(ShutterState.ShutterClosing), "park", Closing, Allowed, Closing, Closing, Closing, Closing)]
    // Without a shutter
    [InlineData(nameof(ShutterState.ShutterNone), "", Allowed, Allowed, Allowed, Allowed, Allowed, Allowed)]
    [InlineData(nameof(ShutterState.ShutterNone), "park", Allowed, Allowed, Allowed, Allowed, Allowed, Allowed)]
    public void Nothing_is_ended_while_the_shutter_closes(
        string shutter, string job, string? open, string? close, string? turn, string? followOn, string? followOff, string? cancel)
    {
        ShutterState state = Enum.Parse<ShutterState>(shutter);
        var now = new DomeSituation(state != ShutterState.ShutterNone, state, job.StartsWith("close"), job == "close sent", job == "park");
        Assert.Equal([open, close, turn, followOn, followOff, cancel], new[]
        {
            DomeIntent.Open, DomeIntent.Close, DomeIntent.Turn, DomeIntent.FollowOn, DomeIntent.FollowOff, DomeIntent.Cancel
        }.Select(intent => DomeInterlock.Refuses(intent, now)));
    }
}
