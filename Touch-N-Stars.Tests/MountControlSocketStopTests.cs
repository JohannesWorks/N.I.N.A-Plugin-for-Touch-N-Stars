using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using NINA.Core.Enum;
using TouchNStars.Server;
using Xunit;

namespace TouchNStars.Tests;

public class MountControlSocketStopTests
{
    [Fact]
    public void AFailedStopOfOneAxisStillStopsTheOther()
    {
        var stops = new ConcurrentBag<(TelescopeAxes, int)>();

        var error = Assert.Throws<InvalidOperationException>(() => MountControlSocket.StopAll((axis, sign) =>
        {
            stops.Add((axis, sign));
            if (axis == TelescopeAxes.Primary)
            {
                throw new InvalidOperationException("not confirmed");
            }
        }));

        Assert.Equal("not confirmed", error.Message);
        Assert.Equal([(TelescopeAxes.Primary, 0), (TelescopeAxes.Secondary, 0)], stops.OrderBy(s => s.Item1));
    }

    [Fact]
    public void AStopThatWaitsForItsAnswerDoesNotHoldBackTheOtherAxis()
    {
        // each stop only returns once the other one has been sent as well
        using var both = new Barrier(2);

        MountControlSocket.StopAll((_, _) => Assert.True(both.SignalAndWait(TimeSpan.FromSeconds(5)), "the other axis is stopped meanwhile"));
    }

    [Fact]
    public void WhenBothStopsFailBothAreReported()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            MountControlSocket.StopAll((axis, _) => throw new InvalidOperationException($"{axis} not confirmed")));

        Assert.Contains("Primary not confirmed", error.Message);
        Assert.Contains("Secondary not confirmed", error.Message);
    }
}
