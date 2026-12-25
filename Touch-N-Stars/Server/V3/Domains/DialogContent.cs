using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;
using NINA.Core.Model;
using NINA.Equipment.Equipment.MyRotator;
using NINA.PlateSolving;
using NINA.WPF.Base.ViewModel;

namespace TouchNStars.Server.V3.Domains;

internal sealed record PlateSolvingDetails([property: JsonPropertyName("solves")] IReadOnlyList<Solve> Solves);

/// <summary>Distances in arcseconds, angles in degrees; without a comparison with the target there are no errors.</summary>
internal sealed record Solve(
    [property: JsonPropertyName("time")] DateTime Time,
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("rotation")] double? Rotation,
    [property: JsonPropertyName("raError")] double? RaError,
    [property: JsonPropertyName("decError")] double? DecError,
    [property: JsonPropertyName("distance")] double? Distance,
    [property: JsonPropertyName("bearing")] double? Bearing);

internal sealed record MeridianFlipDetails(
    [property: JsonPropertyName("remainingSeconds")] int RemainingSeconds,
    [property: JsonPropertyName("steps")] IReadOnlyList<FlipStep> Steps);

internal sealed record FlipStep(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("finished")] bool Finished,
    [property: JsonPropertyName("isCurrent")] bool IsCurrent);

internal sealed record ManualRotatorDetails(
    [property: JsonPropertyName("position")] float Position,
    [property: JsonPropertyName("targetPosition")] float TargetPosition,
    [property: JsonPropertyName("rotation")] float Rotation,
    [property: JsonPropertyName("direction")] string Direction);

/// <summary>Reads what a dialog shows from its view model. These are the same classes on NINA and PINS.</summary>
internal sealed class DialogContent(Action<string> logWarning)
{
    private readonly HashSet<string> failed = new();

    /// <summary>
    /// Adds text and details; the text the host has only counts for a view model without one. A view model that fails loses them, but its dialog can still be answered.
    /// </summary>
    public OpenDialog Describe(OpenDialog dialog, object content)
    {
        try
        {
            return dialog with
            {
                Text = HasText(content) ? Text(content) : dialog.Text,
                PlateSolving = content is PlateSolvingStatusVM solving ? Read(solving) : null,
                MeridianFlip = content is MeridianFlipVM flip ? Read(flip) : null,
                ManualRotator = content is ManualRotator rotator
                    ? new ManualRotatorDetails(rotator.Position, rotator.AbsTargetPosition, rotator.Rotation, rotator.Direction)
                    : null
            };
        }
        catch (Exception ex)
        {
            if (failed.Add(dialog.Type)) logWarning($"v3: the dialog '{dialog.Type}' could not be read: {ex}");
            return dialog;
        }
    }

    private static bool HasText(object content) => TextProperties(content).Any();

    private static string Text(object content) => TextProperties(content)
        .Select(property => property.GetValue(content))
        .Select(value => value is ApplicationStatus status ? status.Status : value as string)
        .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));

    /// <summary>By name, for the dialogs of plugins and because the ones of NINA have nothing in common.</summary>
    private static IEnumerable<PropertyInfo> TextProperties(object content) => ((string[])["Message", "Text", "Status"])
        .Select(name => content.GetType().GetProperty(name))
        .Where(property => property != null && (property.PropertyType == typeof(string) || property.PropertyType == typeof(ApplicationStatus)));

    // ToArray, because on PINS other threads add to it at the same time
    private static PlateSolvingDetails Read(PlateSolvingStatusVM solving) =>
        new(solving.PlateSolveHistory.ToArray().Select(Read).ToArray());

    private static Solve Read(PlateSolveResult result) => new(
        result.SolveTime, result.Success, Known(result.PositionAngle),
        Known(result.Separation?.RA?.ArcSeconds), Known(result.Separation?.Dec?.ArcSeconds),
        Known(result.Separation?.Distance?.ArcSeconds), Known(result.Separation?.Bearing?.Degree));

    private static double? Known(double? value) => value is { } number && double.IsFinite(number) ? number : null;

    private static MeridianFlipDetails Read(MeridianFlipVM flip) => new(
        Math.Max(0, (int)flip.RemainingTime.TotalSeconds),
        flip.Steps?.Select(step => new FlipStep(step.Id, step.Title, step.Finished, step == flip.Steps.ActiveStep)).ToArray() ?? []);
}
