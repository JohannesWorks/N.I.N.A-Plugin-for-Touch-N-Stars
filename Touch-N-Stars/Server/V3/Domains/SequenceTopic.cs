using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// The <c>sequence</c> topic: what changes while a sequence runs. Its content, such as names and settings, is a request
/// of its own; the ids are the same.
/// </summary>
internal sealed record SequenceTopic
{
    [JsonPropertyName("loaded")] public bool Loaded { get; init; }
    [JsonPropertyName("running")] public bool Running { get; init; }

    /// <summary>Null as long as NINA has no sequence at all, not even an empty one.</summary>
    [JsonPropertyName("revision")] public string Revision { get; init; }
    [JsonPropertyName("targetCount")] public int? TargetCount { get; init; }
    [JsonPropertyName("target")] public SequenceTarget Target { get; init; }
    [JsonPropertyName("runningItems")] public IReadOnlyList<SequenceEntity> RunningItems { get; init; }
    [JsonPropertyName("activeConditions")] public IReadOnlyList<SequenceEntity> ActiveConditions { get; init; }

    /// <summary>By id; without the many that have not run yet.</summary>
    [JsonPropertyName("status")] public IReadOnlyDictionary<string, string> Status { get; init; }

    /// <summary>By id; only those that have any.</summary>
    [JsonPropertyName("values")] public IReadOnlyDictionary<string, IReadOnlyDictionary<string, object>> Values { get; init; }
}

internal sealed record SequenceTarget(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("number")] int Number);

internal sealed record SequenceEntity(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("type")] string Type);
