using System;
using System.Text.Json.Serialization;

namespace TouchNStars.Server.V3.Integrations.Tppa;

/// <summary>The topic <c>tppa</c>. What the last alignment has measured stays until the next one begins.</summary>
internal sealed record TppaTopic([property: JsonPropertyName("state")] string State)
{
    /// <summary>See the topic <c>plugins</c>.</summary>
    public const string NotAvailable = "notAvailable";
    public const string Idle = "idle";
    public const string Running = "running";

    /// <summary>Asked to pause; it stands before the next picture.</summary>
    public const string Pausing = "pausing";
    public const string Paused = "paused";

    public const string Finished = "finished";
    public const string Stopped = "stopped";
    public const string Failed = "failed";

    /// <summary>An instruction of the sequence, which only the sequence can stop.</summary>
    [JsonPropertyName("inSequence")] public bool InSequence { get; init; }
    [JsonPropertyName("startedAt")] public DateTime? StartedAt { get; init; }
    [JsonPropertyName("endedAt")] public DateTime? EndedAt { get; init; }

    /// <summary>How the last one ended, null if it is not known.</summary>
    [JsonPropertyName("result")] public string Result { get; init; }

    /// <summary>TPPA's own text on what it is doing.</summary>
    [JsonPropertyName("status")] public string Status { get; init; }

    /// <summary>From 0 to 1.</summary>
    [JsonPropertyName("progress")] public double? Progress { get; init; }
    [JsonPropertyName("last")] public TppaMeasurement Last { get; init; }

    [JsonIgnore] public bool IsActive => State is Running or Pausing or Paused;
    [JsonIgnore] public bool InActiveSequence => IsActive && InSequence;
}

/// <summary>What TPPA has measured, with its names. A value it does not have is null.</summary>
/// <param name="Number">Counts the measurements of this alignment, from 1.</param>
internal sealed record TppaMeasurement(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("date")] DateTime Date)
{
    /// <summary>In degrees, like the next two.</summary>
    public double? AzimuthError { get; init; }
    public double? AltitudeError { get; init; }
    public double? TotalError { get; init; }

    /// <summary>In arcminutes.</summary>
    public double? AlignmentTolerance { get; init; }

    // Only the fork for PINS
    public bool? InitialErrorLarge { get; init; }
    public bool? InitialErrorHuge { get; init; }
    public bool? DeclinationSpreadLarge { get; init; }
    public double? DeclinationSpreadArcsec { get; init; }
    public bool? NearEastWest { get; init; }
    public double? DistanceToEastWest { get; init; }
}
