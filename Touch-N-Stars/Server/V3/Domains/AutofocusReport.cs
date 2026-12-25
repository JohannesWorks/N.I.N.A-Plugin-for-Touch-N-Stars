using System;
using System.IO;
using System.Linq;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// The report of an autofocus run that NINA and Hocus Focus write as a file, with the names they use. NINA writes one for
/// every attempt that got as far as a curve, also if it rejects the result afterwards.
/// </summary>
internal sealed record AutofocusReport(
    DateTime Timestamp, double Temperature, string Filter, string Method, string Fitting,
    AutofocusReport.Point InitialFocusPoint, AutofocusReport.Point CalculatedFocusPoint, AutofocusReport.Point[] MeasurePoints,
    AutofocusReport.Points Intersections, AutofocusReport.Formulas Fittings, AutofocusReport.Qualities RSquares)
{
    private const long MaximumSize = 1024 * 1024;

    internal sealed record Point(double Position, double Value, double Error);
    internal sealed record Points(Point TrendLineIntersection, Point HyperbolicMinimum, Point QuadraticMinimum, Point GaussianMaximum);
    internal sealed record Formulas(string Quadratic, string Hyperbolic, string Gaussian, string LeftTrend, string RightTrend);
    internal sealed record Qualities(double? Quadratic, double? Hyperbolic, double? LeftTrend, double? RightTrend);

    /// <summary>
    /// The newest one, null if there is none. One of the future only if there is no other: it was written before the
    /// clock was set back.
    /// </summary>
    public static AutofocusReport ReadNewest(string folder, DateTime now)
    {
        DateTime latest = now.AddMinutes(1);
        var directory = new DirectoryInfo(folder);
        FileInfo newest = directory.Exists ? directory.EnumerateFiles("*.json")
            .MaxBy(file => (file.LastWriteTimeUtc <= latest, file.LastWriteTimeUtc)) : null;
        if (newest == null || newest.Length > MaximumSize) return null;

        // NINA may still be writing it
        using var stream = new FileStream(newest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var content = new MemoryStream();
        stream.CopyTo(content);
        return ContractJson.Deserialize<AutofocusReport>(content.GetBuffer().AsSpan(0, (int)content.Length));
    }

    /// <summary>Adds what the report knows; what the run itself told goes first, apart from the points.</summary>
    /// <param name="found">Whether its focus point was the result of the run. NINA also writes one it then rejects.</param>
    public AutofocusResult AddTo(AutofocusResult result, bool found) => result with
    {
        Position = found ? result.Position ?? Rounded(CalculatedFocusPoint?.Position, 2) : null,
        Value = found ? Rounded(CalculatedFocusPoint?.Value, 4) : null,
        InitialPosition = Rounded(InitialFocusPoint?.Position, 2),
        // Not measured if NINA checks the curve instead
        InitialValue = InitialFocusPoint?.Value > 0 ? Rounded(InitialFocusPoint.Value, 4) : null,
        Temperature = result.Temperature ?? Rounded(Temperature, 2),
        Filter = result.Filter ?? Text(Filter),
        Method = Text(Method),
        Fit = Text(Fitting),
        Points = MeasurePoints?.TakeLast(AutofocusRuns.MaximumPoints)
            .Select(point => new AutofocusPoint(Math.Round(point.Position, 2), Rounded(point.Value, 4), Rounded(point.Error, 4))).ToArray() ?? result.Points,
        Fits = new AutofocusFits(
            Curve(Intersections?.HyperbolicMinimum, RSquares?.Hyperbolic, Fittings?.Hyperbolic),
            Curve(Intersections?.QuadraticMinimum, RSquares?.Quadratic, Fittings?.Quadratic),
            Curve(Intersections?.GaussianMaximum, null, Fittings?.Gaussian),
            Text(Fittings?.LeftTrend) == null && Text(Fittings?.RightTrend) == null ? null : new TrendLines(
                Rounded(Intersections?.TrendLineIntersection?.Position, 2), Rounded(Intersections?.TrendLineIntersection?.Value, 4),
                Rounded(RSquares?.LeftTrend, 4), Rounded(RSquares?.RightTrend, 4), Text(Fittings.LeftTrend), Text(Fittings.RightTrend)))
    };

    private static AutofocusFit Curve(Point extreme, double? rSquared, string formula) => Text(formula) == null
        ? null
        : new AutofocusFit(Rounded(extreme?.Position, 2), Rounded(extreme?.Value, 4), Rounded(rSquared, 4), formula);

    private static string Text(string text) => string.IsNullOrWhiteSpace(text) ? null : text;

    /// <summary>Null for NaN and infinity: there is no such value.</summary>
    public static double? Rounded(double? value, int digits) => value is { } number && double.IsFinite(number) ? Math.Round(number, digits) : null;
}
