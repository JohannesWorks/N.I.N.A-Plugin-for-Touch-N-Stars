using System;
using System.Buffers;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace TouchNStars.Server.V3.Core;

/// <summary>
/// The state behind <c>GET /api/v3/state</c> and the events of <c>/ws/events</c>, see docs/rebuild/CONTRACT.md in the
/// app repository.
///
/// Producers only hand a value over (<see cref="Set"/>, <see cref="Raise"/>) and return at once. Serializing,
/// comparing and numbering happen on a timer thread. The number, the topic it changes and the queues of the clients
/// change together under one lock, so a state never contains half an event and no client sees a gap.
/// </summary>
internal sealed class LiveState : IDisposable
{
    public const int DefaultClientQueueSize = 256;
    public static readonly TimeSpan MinimumChangeInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);

    private sealed record OneTimeEvent(string Topic, string Type, object Data);

    private readonly TimeProvider time;
    private readonly Action<string> logWarning;
    private readonly int clientQueueSize;
    private readonly ITimer publishTimer;
    private readonly ITimer heartbeatTimer;

    // What the producers handed over. Held only for a moment: a NINA callback waits for it.
    private readonly object inputGate = new();
    private readonly Dictionary<string, object> changedTopics = new();
    private readonly List<OneTimeEvent> oneTimeEvents = new();
    private bool disposed;

    // One publisher at a time, so that the values of a topic are numbered in the order they came.
    private readonly object publishGate = new();
    private readonly Dictionary<string, long> lastChangeSentAt = new();

    // The state with its number, and who hears about the next one.
    private readonly object stateGate = new();
    private readonly HashSet<EventSubscription> subscriptions = new();
    private StateSnapshot current = StateSnapshot.Empty;

    /// <param name="capabilities">What this rig can do; fixed while the plugin runs.</param>
    /// <param name="logWarning">Where problems are reported; the core does not know NINA's logger.</param>
    /// <param name="session">Only for tests; otherwise random.</param>
    public LiveState(
        IReadOnlyDictionary<string, bool> capabilities,
        TimeProvider time = null,
        Action<string> logWarning = null,
        int clientQueueSize = DefaultClientQueueSize,
        string session = null)
    {
        Capabilities = capabilities;
        Session = session ?? RandomNumberGenerator.GetHexString(12, lowercase: true);
        this.time = time ?? TimeProvider.System;
        this.logWarning = logWarning ?? (_ => { });
        this.clientQueueSize = clientQueueSize;
        publishTimer = this.time.CreateTimer(_ => Guard(Publish), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        heartbeatTimer = this.time.CreateTimer(_ => Guard(SendHeartbeat), null, HeartbeatInterval, HeartbeatInterval);
    }

    public string Session { get; }

    public IReadOnlyDictionary<string, bool> Capabilities { get; }

    /// <summary>
    /// The new content of a topic. Becomes a <c>changed</c> event if it differs from the last one, at most once per
    /// second; values in between are replaced by newer ones.
    /// </summary>
    /// <param name="content">Serialized later on another thread, so it must not change any more.</param>
    public void Set(string topic, object content)
    {
        lock (inputGate)
        {
            if (disposed) return;
            changedTopics[topic] = content;
            publishTimer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>A one-time event. Always sent, never merged. What has to survive a gap must be part of a topic too.</summary>
    /// <param name="data">Serialized later on another thread, so it must not change any more.</param>
    public void Raise(string topic, string type, object data)
    {
        lock (inputGate)
        {
            if (disposed) return;
            oneTimeEvents.Add(new OneTimeEvent(topic, type, data));
            publishTimer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>The complete state as JSON.</summary>
    public string GetStateJson()
    {
        StateSnapshot snapshot;
        lock (stateGate)
        {
            snapshot = current;
        }
        return WriteJson(writer => snapshot.WriteTo(writer, Session, Capabilities));
    }

    /// <summary>
    /// Every event from now on. The first message is a heartbeat: the client sees its WebSocket open a moment before
    /// the server gets here, and an event in between would otherwise go unnoticed until the next message.
    /// </summary>
    public EventSubscription Subscribe()
    {
        var subscription = new EventSubscription(clientQueueSize, Remove);
        lock (stateGate)
        {
            subscription.TryEnqueue(HeartbeatJson());
            subscriptions.Add(subscription);
        }

        // Checked after adding: Dispose sets the flag before it ends the subscriptions, so none is left open.
        bool ended;
        lock (inputGate)
        {
            ended = disposed;
        }
        if (ended) Remove(subscription);
        return subscription;
    }

    public void Dispose()
    {
        lock (inputGate)
        {
            if (disposed) return;
            disposed = true;
            changedTopics.Clear();
            oneTimeEvents.Clear();
        }

        publishTimer.Dispose();
        heartbeatTimer.Dispose();
        lock (stateGate)
        {
            foreach (EventSubscription subscription in subscriptions)
            {
                subscription.Complete();
            }
            subscriptions.Clear();
        }
    }

    private void Remove(EventSubscription subscription)
    {
        lock (stateGate)
        {
            subscriptions.Remove(subscription);
        }
        subscription.Complete();
    }

    private void Publish()
    {
        lock (publishGate)
        {
            OneTimeEvent[] events;
            var changes = new List<KeyValuePair<string, object>>();
            lock (inputGate)
            {
                if (disposed) return;
                events = [.. oneTimeEvents];
                oneTimeEvents.Clear();
                foreach (var change in changedTopics)
                {
                    if (WaitBeforeNextChange(change.Key) <= TimeSpan.Zero) changes.Add(change);
                }
                foreach (var change in changes)
                {
                    changedTopics.Remove(change.Key);
                }
            }

            foreach (var (topic, content) in changes)
            {
                string json = ToJson(topic, content);
                if (IsCurrent(topic, json)) continue;
                Commit(topic, "changed", json, newContent: json);
                lastChangeSentAt[topic] = time.GetTimestamp();
            }

            foreach (OneTimeEvent e in events)
            {
                Commit(e.Topic, e.Type, ToJson(e.Topic, e.Data), newContent: null);
            }

            ScheduleNext();
        }
    }

    /// <summary>Wakes the publisher up for the values that came too early or during the last run.</summary>
    private void ScheduleNext()
    {
        lock (inputGate)
        {
            if (disposed) return;
            TimeSpan? next = oneTimeEvents.Count > 0 ? TimeSpan.Zero : null;
            foreach (string topic in changedTopics.Keys)
            {
                TimeSpan wait = WaitBeforeNextChange(topic);
                if (next == null || wait < next) next = wait;
            }
            if (next is { } due)
            {
                // Timers count in whole milliseconds; rounding down would wake up too early, over and over.
                publishTimer.Change(TimeSpan.FromMilliseconds(Math.Max(0, Math.Ceiling(due.TotalMilliseconds))), Timeout.InfiniteTimeSpan);
            }
        }
    }

    // The monotonic clock: a Raspberry Pi without a battery-backed clock jumps when it gets the time.
    private TimeSpan WaitBeforeNextChange(string topic) =>
        lastChangeSentAt.TryGetValue(topic, out long sentAt) ? MinimumChangeInterval - time.GetElapsedTime(sentAt) : TimeSpan.Zero;

    private bool IsCurrent(string topic, string json)
    {
        lock (stateGate)
        {
            return current.Contains(topic, json);
        }
    }

    private void Commit(string topic, string type, string data, string newContent)
    {
        lock (stateGate)
        {
            current = current.Next(topic, newContent);
            Send(WriteJson(writer =>
            {
                writer.WriteString("session", Session);
                writer.WriteNumber("seq", current.Seq);
                writer.WriteString("topic", topic);
                writer.WriteString("type", type);
                writer.WritePropertyName("data");
                writer.WriteRawValue(data);
            }));
        }
    }

    private void SendHeartbeat()
    {
        lock (stateGate)
        {
            Send(HeartbeatJson());
        }
    }

    private string HeartbeatJson() => WriteJson(writer =>
    {
        writer.WriteString("session", Session);
        writer.WriteNumber("seq", current.Seq);
        writer.WriteString("type", "heartbeat");
    });

    /// <summary>Only puts the message into the queues, so it cannot block.</summary>
    private void Send(string message) => subscriptions.RemoveWhere(subscription => !subscription.TryEnqueue(message));

    /// <summary>One value that cannot be serialized must not stop the other topics.</summary>
    private string ToJson(string topic, object content)
    {
        try
        {
            return ContractJson.Serialize(content);
        }
        catch (Exception ex)
        {
            logWarning($"v3: the topic '{topic}' could not be serialized: {ex}");
            return ContractJson.Serialize(TopicError.ReadFailed(topic, ex.Message));
        }
    }

    private static string WriteJson(Action<Utf8JsonWriter> writeProperties)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writeProperties(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>An exception on a timer thread would end the whole NINA process.</summary>
    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            logWarning($"v3: {ex}");
        }
    }
}
