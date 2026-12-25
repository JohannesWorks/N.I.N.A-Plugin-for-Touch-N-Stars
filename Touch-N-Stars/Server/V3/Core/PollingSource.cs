using System;
using System.Threading;
using System.Threading.Tasks;

namespace TouchNStars.Server.V3.Core;

/// <summary>
/// Feeds one topic from something that has to be asked. A read that takes long only delays the next one; nothing is
/// published after Dispose, which never waits for a read.
/// </summary>
internal sealed class PollingSource(
    string topic, Func<Task<object>> read, LiveState state, Action<string> logWarning, TimeProvider time = null) : ITopicSource
{
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    private readonly object gate = new();
    private ITimer timer;
    private object last;
    private bool reading;
    private bool failed;
    private bool disposed;

    public void Start()
    {
        lock (gate)
        {
            if (!disposed) timer = (time ?? TimeProvider.System).CreateTimer(callback => _ = Poll(), null, TimeSpan.Zero, Interval);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            timer?.Dispose();
        }
    }

    private async Task Poll()
    {
        lock (gate)
        {
            if (disposed || reading) return;
            reading = true;
        }

        object content = null;
        Exception failure = null;
        try
        {
            content = await read().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        lock (gate)
        {
            reading = false;
            if (disposed) return;
            if (failure != null)
            {
                // Once, not with every poll
                if (!failed) logWarning($"v3: the topic '{topic}' could not be read: {failure}");
                state.Set(topic, TopicError.ReadFailed(topic, failure.Message));
            }
            // The same object means that nothing has changed
            else if (!ReferenceEquals(content, last))
            {
                state.Set(topic, content);
            }
            failed = failure != null;
            last = content;
        }
    }
}
