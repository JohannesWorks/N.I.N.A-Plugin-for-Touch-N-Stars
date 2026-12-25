using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using NINA.Core.Model;
using NINA.Core.SignalR;

namespace TouchNStars.Server.V3.Platform;

/// <summary>The topic <c>progress</c>: what PINS shows in the status bar of its clients.</summary>
internal sealed record ProgressTopic(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("time")] DateTime Time,
    [property: JsonPropertyName("lines")] IReadOnlyList<ProgressLine> Lines)
{
    public static Task<object> Read() => Task.FromResult<object>(SignalRProgressBroadcaster.GetActiveProgresses()
        .Select(message => new ProgressTopic(message.Source, message.Timestamp, LinesOf(message).ToArray()))
        .Where(progress => progress.Lines.Count > 0)
        .OrderBy(progress => progress.Source, StringComparer.Ordinal)
        .ToArray());

    private static IEnumerable<ProgressLine> LinesOf(ProgressMessage message) => ((ProgressLine[])
    [
        ProgressLine.From(1, message.Status, message.ProgressType, message.Progress, message.MaxProgress),
        ProgressLine.From(2, message.Status2, message.ProgressType2, message.Progress2, message.MaxProgress2),
        ProgressLine.From(3, message.Status3, message.ProgressType3, message.Progress3, message.MaxProgress3)
    ]).Where(line => !string.IsNullOrWhiteSpace(line.Text));
}

internal sealed record ProgressLine(
    [property: JsonPropertyName("slot")] int Slot,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("value")] double? Value,
    [property: JsonPropertyName("max")] double? Max)
{
    /// <summary>NINA reports a negative progress when it does not know it, and a maximum of 0 when there is nothing to do.</summary>
    public static ProgressLine From(int slot, string text, ApplicationStatus.StatusProgressType type, double value, int maxValue)
    {
        int max = type == ApplicationStatus.StatusProgressType.Percent ? 1 : maxValue;
        return value >= 0 && double.IsFinite(value) && max > 0 ? new(slot, text, value, max) : new(slot, text, null, null);
    }
}
