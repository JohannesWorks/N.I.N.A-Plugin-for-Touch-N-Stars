namespace TouchNStars.Tests.V3;

/// <summary>A clock that only moves when a test moves it; due timers run on the calling thread.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object gate = new();
    private readonly List<ManualTimer> timers = new();
    private TimeSpan now = TimeSpan.Zero;

    /// <summary>The time of the day at the beginning.</summary>
    public static readonly DateTime Start = new(2026, 12, 25, 21, 30, 0, DateTimeKind.Utc);

    /// <summary>Whether the clock was set, by how much.</summary>
    public TimeSpan ClockSetBy { get; set; }

    public override DateTimeOffset GetUtcNow()
    {
        lock (gate) return new DateTimeOffset(Start + ClockSetBy + now);
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (gate) return now.Ticks;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (gate) timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Runs what is due now.</summary>
    public void Run() => Advance(TimeSpan.Zero);

    public void Advance(TimeSpan by)
    {
        TimeSpan target;
        lock (gate) target = now + by;
        while (true)
        {
            ManualTimer? next;
            lock (gate)
            {
                next = timers.Where(t => t.Due <= target).MinBy(t => t.Due);
                if (next == null)
                {
                    now = target;
                    return;
                }
                if (next.Due > now) now = next.Due.Value;
                next.Due = next.Period == Timeout.InfiniteTimeSpan ? null : now + next.Period;
            }
            next.Fire();
        }
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public TimeSpan? Due { get; set; }
        public TimeSpan Period { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.gate)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner.now + dueTime;
                Period = period;
            }
            return true;
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (owner.gate) owner.timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
