using System;

namespace TouchNStars.Server.V3.Core;

/// <summary>Something that feeds the state between <see cref="Start"/> and Dispose. Neither of them throws.</summary>
internal interface ITopicSource : IDisposable
{
    void Start();
}

/// <summary>
/// Feeds one topic from one device. NINA hands over its info object with every poll and goes on changing it afterwards,
/// so <see cref="Read"/> has to copy. Whatever goes wrong only turns this topic into an error.
/// </summary>
internal abstract class TopicSource<TInfo> : ITopicSource where TInfo : class
{
    private readonly string topic;
    private readonly LiveState state;
    private readonly Action<string> logWarning;

    // NINA calls back from its poll, but also from the threads of exposures, guide steps or the user interface. Without
    // the lock an older copy could be handed over after a newer one.
    private readonly object gate = new();
    private TInfo last;
    private bool failed;
    private bool disposed;

    protected TopicSource(string topic, LiveState state, Action<string> logWarning)
    {
        this.topic = topic;
        this.state = state;
        this.logWarning = logWarning;
    }

    /// <summary>Registers with NINA, which answers with the current info right away.</summary>
    protected abstract void Register();

    /// <summary>
    /// Undoes <see cref="Register"/> and everything <see cref="Read"/> subscribed to. The consumer first: a failure in
    /// the rest must not leave it registered.
    /// </summary>
    protected abstract void Unregister();

    /// <summary>
    /// An immutable copy of the info. Runs on a thread of NINA: only values NINA already holds, no call to the device.
    /// Never runs twice at the same time, nor after Dispose.
    /// </summary>
    protected abstract object Read(TInfo info);

    public void Start()
    {
        try
        {
            Register();
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                Fail(ex);
            }
        }
    }

    /// <summary>The callback of NINA's mediator.</summary>
    public void UpdateDeviceInfo(TInfo deviceInfo)
    {
        lock (gate)
        {
            last = deviceInfo;
            Publish();
        }
    }

    /// <summary>For changes the mediator does not report. Before its first report there is nothing to tell yet.</summary>
    protected void Refresh()
    {
        lock (gate)
        {
            if (last != null) Publish();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            // A callback that is already on its way must not subscribe to anything again.
            if (disposed) return;
            disposed = true;
        }

        try
        {
            Unregister();
        }
        catch (Exception ex)
        {
            logWarning($"v3: the topic '{topic}' could not be unregistered: {ex}");
        }
    }

    private void Publish()
    {
        if (disposed) return;
        try
        {
            state.Set(topic, Read(last));
            failed = false;
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void Fail(Exception ex)
    {
        // Once, not with every poll
        if (!failed) logWarning($"v3: the topic '{topic}' could not be read: {ex}");
        failed = true;
        state.Set(topic, TopicError.ReadFailed(topic, ex.Message));
    }
}
