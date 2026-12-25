using System;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace TouchNStars.Server.V3.Core;

/// <summary>
/// The events of one client, in order and without gaps. When the client falls behind by more than the queue holds,
/// <see cref="Overflow"/> completes and the client has to be disconnected: it then misses events, which only a new
/// connection repairs.
/// </summary>
internal sealed class EventSubscription : IDisposable
{
    private readonly Channel<string> queue;
    private readonly Action<EventSubscription> remove;
    private readonly TaskCompletionSource overflow = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal EventSubscription(int capacity, Action<EventSubscription> remove)
    {
        this.remove = remove;
        // Wait makes TryWrite return false on a full queue; the Drop modes would lose events silently.
        queue = Channel.CreateBounded<string>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    }

    /// <summary>The messages to send; completes when the subscription ends.</summary>
    public ChannelReader<string> Messages => queue.Reader;

    /// <summary>Completes when the queue was full.</summary>
    public Task Overflow => overflow.Task;

    public void Dispose() => remove(this);

    /// <summary>Never blocks; false when the queue is full, which ends the subscription.</summary>
    internal bool TryEnqueue(string message)
    {
        if (queue.Writer.TryWrite(message))
        {
            return true;
        }

        Complete();
        overflow.TrySetResult();
        return false;
    }

    internal void Complete() => queue.Writer.TryComplete();
}
