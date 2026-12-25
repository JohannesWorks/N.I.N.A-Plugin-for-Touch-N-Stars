using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.Json;

namespace TouchNStars.Server.V3.Core;

/// <summary>
/// The topics together with the number of the last event they contain. Immutable, and the topics can only be written
/// together with their number, so a state that mixes two moments cannot be put together by accident.
/// </summary>
internal sealed class StateSnapshot
{
    public static readonly StateSnapshot Empty = new(0, ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal));

    private readonly ImmutableSortedDictionary<string, string> topics;

    private StateSnapshot(long seq, ImmutableSortedDictionary<string, string> topics)
    {
        Seq = seq;
        this.topics = topics;
    }

    public long Seq { get; }

    /// <summary>The state after the next event.</summary>
    /// <param name="newContent">The topic's new content as JSON; null for a one-time event, which changes no topic.</param>
    public StateSnapshot Next(string topic, string newContent) =>
        new(Seq + 1, newContent == null ? topics : topics.SetItem(topic, newContent));

    public bool Contains(string topic, string json) => topics.TryGetValue(topic, out string current) && current == json;

    public void WriteTo(Utf8JsonWriter writer, string session, IReadOnlyDictionary<string, bool> capabilities)
    {
        writer.WriteString("session", session);
        writer.WriteNumber("seq", Seq);
        writer.WritePropertyName("capabilities");
        writer.WriteRawValue(ContractJson.Serialize(capabilities));
        writer.WriteStartObject("topics");
        foreach (var (topic, json) in topics)
        {
            writer.WritePropertyName(topic);
            writer.WriteRawValue(json);
        }
        writer.WriteEndObject();
    }
}
