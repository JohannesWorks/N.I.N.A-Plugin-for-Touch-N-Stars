using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace TouchNStars.Server.V3.Domains;

/// <summary>The <c>autofocus</c> topic: the run that is going on, and how the last one ended.</summary>
internal sealed record AutofocusTopic(
    [property: JsonPropertyName("running")] bool Running,
    [property: JsonPropertyName("run")] AutofocusRun Run,
    [property: JsonPropertyName("lastRun")] AutofocusResult LastRun);

internal sealed record AutofocusRun(
    [property: JsonPropertyName("startedAt")] DateTime? StartedAt,
    [property: JsonPropertyName("startedBy")] string StartedBy,
    [property: JsonPropertyName("attempt")] int Attempt,
    [property: JsonPropertyName("points")] IReadOnlyList<AutofocusPoint> Points);

/// <param name="Value">HFR in pixels, or the contrast.</param>
internal sealed record AutofocusPoint(
    [property: JsonPropertyName("position")] double Position,
    [property: JsonPropertyName("value")] double? Value,
    [property: JsonPropertyName("error")] double? Error = null);

internal sealed record AutofocusResult
{
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Canceled = "canceled";

    /// <summary>Null if nobody was there to see it: NINA's report does not tell.</summary>
    [JsonPropertyName("result")] public string Result { get; init; }
    [JsonPropertyName("message")] public string Message { get; init; }
    [JsonPropertyName("startedAt")] public DateTime? StartedAt { get; init; }
    [JsonPropertyName("startedBy")] public string StartedBy { get; init; }
    [JsonPropertyName("endedAt")] public DateTime EndedAt { get; init; }
    [JsonPropertyName("position")] public double? Position { get; init; }
    [JsonPropertyName("value")] public double? Value { get; init; }
    [JsonPropertyName("initialPosition")] public double? InitialPosition { get; init; }
    [JsonPropertyName("initialValue")] public double? InitialValue { get; init; }
    [JsonPropertyName("temperature")] public double? Temperature { get; init; }
    [JsonPropertyName("filter")] public string Filter { get; init; }
    [JsonPropertyName("method")] public string Method { get; init; }
    [JsonPropertyName("fit")] public string Fit { get; init; }
    [JsonPropertyName("points")] public IReadOnlyList<AutofocusPoint> Points { get; init; } = [];
    [JsonPropertyName("fits")] public AutofocusFits Fits { get; init; }
}

internal sealed record AutofocusFits(
    [property: JsonPropertyName("hyperbolic")] AutofocusFit Hyperbolic,
    [property: JsonPropertyName("quadratic")] AutofocusFit Quadratic,
    [property: JsonPropertyName("gaussian")] AutofocusFit Gaussian,
    [property: JsonPropertyName("trendLines")] TrendLines TrendLines);

/// <summary>A curve through the points and its lowest point; the Gaussian one is for the contrast and has a highest one.</summary>
internal sealed record AutofocusFit(
    [property: JsonPropertyName("position")] double? Position,
    [property: JsonPropertyName("value")] double? Value,
    [property: JsonPropertyName("rSquared")] double? RSquared,
    [property: JsonPropertyName("formula")] string Formula);

/// <summary>Two straight lines and where they meet.</summary>
internal sealed record TrendLines(
    [property: JsonPropertyName("position")] double? Position,
    [property: JsonPropertyName("value")] double? Value,
    [property: JsonPropertyName("leftRSquared")] double? LeftRSquared,
    [property: JsonPropertyName("rightRSquared")] double? RightRSquared,
    [property: JsonPropertyName("leftFormula")] string LeftFormula,
    [property: JsonPropertyName("rightFormula")] string RightFormula);
