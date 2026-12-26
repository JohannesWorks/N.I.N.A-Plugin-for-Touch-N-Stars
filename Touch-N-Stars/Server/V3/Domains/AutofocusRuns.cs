using System;
using System.Globalization;
using System.Linq;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// Follows autofocus runs from what NINA tells about them. It broadcasts the start, every point and a success, but a
/// failure or a cancellation only shows in its log, for its own autofocus and for Hocus Focus alike.
///
/// All methods only store and return at once: a run of NINA waits for them.
/// </summary>
internal sealed class AutofocusRuns(TimeProvider time)
{
    /// <summary>More than any sensible run has; so that a strange one cannot make the topic grow without end.</summary>
    public const int MaximumPoints = 200;

    /// <summary>A line older than the run by less than this belongs to the run before; by more, the clock was set.</summary>
    private static readonly TimeSpan LateLine = TimeSpan.FromMinutes(1);

    /// <summary>A report later than the end by more than this is of another time: the clock was set in between.</summary>
    private static readonly TimeSpan LateReport = TimeSpan.FromSeconds(10);

    /// <summary>
    /// What NINA and Hocus Focus say right before they give up a run or start it again. Any other error, such as a fit
    /// that is not the one chosen, may be without consequences.
    /// </summary>
    private static readonly string[] KnownReasons =
    [
        "Autofocus failed to complete", "Auto Focus Failed!", "Determined focus point position is outside",
        "New focus point HFR", "Invalid AutoFocus Fitting", "Fit failed.", "Too many failed points",
        "Initial HFR calculation failed", "Failed assessing HFR", "AutoFocus retry loop exceeded"
    ];

    /// <summary>After so many looks without a trace of the run it is over.</summary>
    private const int MissingLooks = 4;

    private sealed record Point(double Position, double? Value, DateTime At);

    private sealed record Run(DateTime? StartedAt, string StartedBy, int Attempt, DateTime? AttemptAt, Point[] Points, Reason Reason);

    private sealed record Reason(string Text, bool Known);

    private readonly object gate = new();
    private Run run;
    private AutofocusResult last;
    private DateTime? lastAttemptAt;
    private int started;
    private int ended;
    private bool awaitsException;

    /// <summary>The last run is over, but nobody has said how.</summary>
    private bool endUnknown;
    private bool seen;
    private int missing;
    private long version;

    /// <summary>Grows with every change.</summary>
    public long Version
    {
        get { lock (gate) return version; }
    }

    /// <summary>The number of the current run, 0 if there is none, and how many have ended.</summary>
    public (int Run, int Ended) Count
    {
        get { lock (gate) return (run == null ? 0 : started, ended); }
    }

    /// <summary>How many runs have begun so far.</summary>
    public int Started
    {
        get { lock (gate) return started; }
    }

    /// <summary>The run that began after <paramref name="before"/> is over, whether its end was seen or not.</summary>
    /// <returns>False if there was one and it did not succeed.</returns>
    public bool Finish(int before, bool canceled)
    {
        lock (gate)
        {
            if (started == before) return true;
            if (run == null) return last.Result == AutofocusResult.Succeeded;
            if (canceled) End(AutofocusResult.Canceled, null);
            else EndUnseen();
            return false;
        }
    }

    /// <summary>What was seen of the last run, and of the current one.</summary>
    public AutofocusTopic Read()
    {
        lock (gate)
        {
            return new AutofocusTopic(run != null,
                run == null ? null : new AutofocusRun(run.StartedAt, run.StartedBy, run.Attempt, Points(run)), last);
        }
    }

    /// <param name="startedBy">Null if not known, or not yet.</param>
    public void Starting(string startedBy)
    {
        lock (gate)
        {
            if (run != null) EndUnseen();
            DateTime now = Now;
            Begin(new Run(now, startedBy, 1, now, [], null));
        }
    }

    /// <summary>A run that was already going on when the plugin started.</summary>
    public void Join()
    {
        lock (gate)
        {
            if (run == null) Begin(new Run(null, null, 1, null, [], null));
        }
    }

    /// <param name="certain">Otherwise it only counts if nothing else is known.</param>
    public void StartedBy(string name, bool certain)
    {
        lock (gate)
        {
            if (run == null || run.StartedBy == name || (run.StartedBy != null && !certain)) return;
            run = run with { StartedBy = name };
            version++;
        }
    }

    public void Measured(double position, double value)
    {
        lock (gate)
        {
            // Hocus Focus still reports the exposures that were under way when a run was canceled. Only as long as no run
            // was seen, a point can be of one that was there before the plugin.
            if (run == null && started > 0) return;
            Join();
            // One per position: a new attempt measures the same ones again
            run = run with
            {
                Points = run.Points.Where(point => point.Position != position)
                    .Append(new Point(position, AutofocusReport.Rounded(value, 4), Now)).TakeLast(MaximumPoints).ToArray()
            };
            version++;
        }
    }

    public void Succeeded(double position, double temperature, string filter)
    {
        lock (gate)
        {
            // Points or not, NINA only reports a run that took place
            Join();
            End(AutofocusResult.Succeeded, null);
            last = last with
            {
                Position = AutofocusReport.Rounded(position, 2),
                Temperature = AutofocusReport.Rounded(temperature, 2),
                Filter = string.IsNullOrWhiteSpace(filter) ? null : filter
            };
        }
    }

    /// <summary>A line of NINA's log: <c>time|level|file|method|line|message</c>, or what follows one, such as an exception.</summary>
    public void Logged(string line)
    {
        // Everything NINA logs comes through here
        bool concerns = line.Contains("AutoFocus", StringComparison.OrdinalIgnoreCase);
        lock (gate)
        {
            if (awaitsException)
            {
                awaitsException = false;
                if (!IsRecord(line) && line.Trim() is { Length: > 0 } exception)
                {
                    last = last with { Message = Shortened(exception) };
                    version++;
                    return;
                }
            }
            if (!concerns || !IsRecord(line)) return;

            string[] parts = line.Split('|', 6);
            if (parts.Length < 6 || parts[1] is not ("ERROR" or "WARNING")) return;
            string level = parts[1], message = parts[5].Trim();
            // Hocus Focus was built on Windows; on PINS its path is not cut down to the name of the file
            string file = parts[2][(parts[2].LastIndexOfAny(['/', '\\']) + 1)..];
            DateTime at = ParseTime(parts[0]);

            bool failure = message.StartsWith("Failure during AutoFocus", StringComparison.OrdinalIgnoreCase);
            string end = message.StartsWith("AutoFocus cancelled", StringComparison.OrdinalIgnoreCase) ? AutofocusResult.Canceled
                : failure || message.StartsWith("AutoFocus timed out", StringComparison.OrdinalIgnoreCase)
                    || message.StartsWith("AutoFocus did not complete successfully", StringComparison.OrdinalIgnoreCase) ? AutofocusResult.Failed
                : null;

            if (run == null || (run.StartedAt is { } startedAt && at < startedAt && startedAt - at < LateLine))
            {
                // Of the run before, read a moment later
                if (end == null || !endUnknown) return;
                endUnknown = false;
                awaitsException = failure;
                last = last with { Result = end, Message = end == AutofocusResult.Failed ? Shortened(message) : null };
                version++;
            }
            else if (end == AutofocusResult.Canceled)
            {
                End(end, null);
            }
            else if (end != null)
            {
                bool told = failure || message.StartsWith("AutoFocus timed out", StringComparison.OrdinalIgnoreCase);
                End(end, told ? message : run.Reason?.Text ?? message);
                awaitsException = failure;
            }
            else if (message.Contains("reattempting", StringComparison.OrdinalIgnoreCase) || message.Contains("re-attempting", StringComparison.OrdinalIgnoreCase))
            {
                run = run with { Attempt = run.Attempt + 1, AttemptAt = at, Points = run.Points.Where(point => point.At > at).ToArray(), Reason = null };
                version++;
            }
            else if (file.StartsWith("AutoFocus", StringComparison.Ordinal))
            {
                // Said before the end, and more helpful than the line about the end
                bool known = KnownReasons.Any(reason => message.StartsWith(reason, StringComparison.OrdinalIgnoreCase));
                if (known || (level == "ERROR" && run.Reason?.Known != true)) run = run with { Reason = new Reason(message, known) };
            }
        }
    }

    /// <summary>
    /// Whether whoever runs the autofocus is seen at it. If that stops without a word about the end, the log could not
    /// be followed, or the plugin only came after the end was announced.
    /// </summary>
    public void Look(bool atWork)
    {
        lock (gate)
        {
            if (run == null) return;
            if (atWork)
            {
                seen = true;
                missing = 0;
            }
            else if (seen && ++missing >= MissingLooks)
            {
                EndUnseen();
            }
        }
    }

    /// <summary>The report of the last run, or of one before the plugin was started.</summary>
    /// <returns>Whether it is that of the last run.</returns>
    public bool Reported(AutofocusReport report)
    {
        lock (gate)
        {
            DateTime at = report.Timestamp.ToUniversalTime();
            // Written within its last attempt; the one before has a report of its own
            if (last != null && (at < (lastAttemptAt ?? last.EndedAt - LateLine) || at > last.EndedAt + LateReport)) return false;
            last = report.AddTo(last ?? new AutofocusResult { EndedAt = at }, last == null || last.Result == AutofocusResult.Succeeded);
            version++;
            return true;
        }
    }

    private void Begin(Run next)
    {
        run = next;
        started++;
        seen = false;
        missing = 0;
        awaitsException = false;
        version++;
    }

    /// <summary>The end got lost. How it ended is only known if a reason was given before.</summary>
    private void EndUnseen()
    {
        bool failed = run.Reason?.Known == true;
        End(failed ? AutofocusResult.Failed : null, failed ? run.Reason.Text : null);
        endUnknown = !failed;
    }

    private void End(string result, string message)
    {
        endUnknown = false;
        last = new AutofocusResult
        {
            Result = result,
            Message = message == null ? null : Shortened(message),
            StartedAt = run.StartedAt,
            StartedBy = run.StartedBy,
            EndedAt = Now,
            Points = Points(run)
        };
        lastAttemptAt = run.AttemptAt;
        run = null;
        ended++;
        version++;
    }

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private static AutofocusPoint[] Points(Run run) =>
        run.Points.OrderBy(point => point.Position).Select(point => new AutofocusPoint(point.Position, point.Value)).ToArray();

    private static string Shortened(string text) => text.Length <= 300 ? text : text[..300];

    /// <summary>One without a message, for an exception alone, has five parts.</summary>
    internal static bool IsRecord(string line) => line.Split('|', 6) is { Length: >= 5 } parts && ParseTime(parts[0]) != default;

    private static DateTime ParseTime(string text) => DateTime.TryParse(text, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out DateTime at) ? at : default;
}
