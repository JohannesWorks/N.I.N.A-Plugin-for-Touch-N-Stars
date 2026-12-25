using System;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using NINA.Core.Utility.Notification;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Platform;

/// <summary>A notification of NINA in the topic <c>messages</c>.</summary>
internal sealed record Message(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("time")] DateTime Time,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("displaySeconds")] int DisplaySeconds);

/// <summary>
/// The topic <c>messages</c>. PINS hands every notification to one delegate. The host sets it for its own clients, at a
/// time that plugins cannot know, and would throw this source out; so every poll checks that it is still in there.
/// </summary>
internal sealed class MessagesSource : ITopicSource
{
    public const int Kept = 50;

    private readonly PollingSource source;
    private readonly Notification.NotificationBroadcaster receive;
    private readonly object gate = new();
    private Message[] messages = [];
    private long lastId;
    private bool disposed;

    public MessagesSource(LiveState state, Action<string> logWarning, TimeProvider time = null)
    {
        receive = Receive;
        source = new PollingSource("messages", Read, state, logWarning, time);
    }

    public void Start()
    {
        Subscribe();
        source.Start();
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            Notification.Broadcaster -= receive;
        }
        source.Dispose();
    }

    private void Subscribe()
    {
        lock (gate)
        {
            if (!disposed && Notification.Broadcaster?.GetInvocationList().Contains(receive) != true) Notification.Broadcaster += receive;
        }
    }

    private Task<object> Read()
    {
        Subscribe();
        lock (gate) return Task.FromResult<object>(messages);
    }

    /// <summary>Called by whatever shows a notification, so it only stores.</summary>
    private Task Receive(NotificationMessage message)
    {
        lock (gate)
        {
            messages = messages.TakeLast(Kept - 1).Append(new Message(
                ++lastId, message.Timestamp, message.Type.ToString().ToLowerInvariant(),
                string.IsNullOrWhiteSpace(message.Title) ? null : message.Title, message.Message ?? "",
                (int)Math.Clamp(message.Lifetime.TotalSeconds, 0, int.MaxValue))).ToArray();
        }
        return Task.CompletedTask;
    }
}
