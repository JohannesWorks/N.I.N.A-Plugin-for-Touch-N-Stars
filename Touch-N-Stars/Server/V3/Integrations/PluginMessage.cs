using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NINA.Plugin.Interfaces;

namespace TouchNStars.Server.V3.Integrations;

/// <summary>What we send to another plugin through NINA's broker.</summary>
internal sealed class PluginMessage(string topic, object content) : IMessage
{
    public Guid SenderId => Guid.Parse(TouchNStars.PluginId);
    public string Sender => nameof(TouchNStars);
    public DateTimeOffset SentAt { get; } = DateTimeOffset.UtcNow;
    public Guid MessageId { get; } = Guid.NewGuid();
    public DateTimeOffset? Expiration => null;
    public Guid? CorrelationId { get; } = Guid.NewGuid();
    public int Version => 1;
    public IDictionary<string, object> CustomHeaders { get; } = new Dictionary<string, object>();
    public string Topic => topic;
    public object Content => content;

    /// <summary>
    /// The broker calls the other plugin on the thread of the sender and says nothing if nobody listens. So never wait for
    /// it without a limit, and look at the plugin whether it has done anything.
    /// </summary>
    public static Task Send(IMessageBroker broker, string topic, object content = null) =>
        Task.Run(() => broker.Publish(new PluginMessage(topic, content)));
}
