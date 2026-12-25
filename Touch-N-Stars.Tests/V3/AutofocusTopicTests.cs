using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using NINA.Core.Enum;
using NINA.Core.Model;
using NINA.Core.Utility.WindowService;
using NINA.Equipment.Equipment.MyFocuser;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Sequencer.Container;
using NINA.Sequencer.SequenceItem.Autofocus;
using NINA.Sequencer.Trigger.Autofocus;
using NINA.Sequencer.Trigger.MeridianFlip;
using NINA.WPF.Base.Interfaces;
using NINA.WPF.Base.Interfaces.ViewModel;
using NINA.WPF.Base.Utility.AutoFocus;
using OxyPlot;
using TouchNStars.Server.Infrastructure;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using Xunit;
using Xunit.Abstractions;

namespace TouchNStars.Tests.V3;

[Collection(MediatorsCollection.Name)]
public sealed class AutofocusTopicTests : IDisposable
{
    private sealed class FakeHost : IAutofocusHost
    {
        public SequenceFocus SequenceFocusing;
        public bool HocusFocusing;
        public Exception? SequenceFails, ReportFails;
        public string? Request;
        public AutofocusReport? Report;
        public int ReportReads, CatchUps;

        public SequenceFocus IsSequenceFocusing() => SequenceFails == null ? SequenceFocusing : throw SequenceFails;
        public bool IsHocusFocusing() => HocusFocusing;
        public string TakeRequest() => Request!;
        public void CatchUpWithLog() => CatchUps++;
        public event Action<string>? Logged;
        public int Listeners => Logged?.GetInvocationList().Length ?? 0;
        public void Log(string line) => Logged?.Invoke(line);

        public AutofocusReport ReadReport()
        {
            ReportReads++;
            return ReportFails == null ? Report! : throw ReportFails;
        }
    }

    private const string Outside = "Determined focus point position is outside of the overall measurement points of the curve.";
    private const string NotCompleted = "AutoFocus did not complete successfully, so restoring the focuser position to 12000";

    private readonly ManualTimeProvider time = new();
    private readonly FakeRig rig = new();
    private readonly FakeHost host = new();
    private readonly List<string> log = new();
    private readonly LiveState state;
    private readonly AutofocusSource source;
    private readonly string folder = Directory.CreateTempSubdirectory("tns-af").FullName;
    private readonly ITestOutputHelper output;

    public AutofocusTopicTests(ITestOutputHelper output)
    {
        this.output = output;
        state = new LiveState(new Dictionary<string, bool>(), time);
        source = new AutofocusSource(rig.Focuser.Mediator, host, state, log.Add, time);
    }

    public void Dispose()
    {
        source.Dispose();
        state.Dispose();
        Directory.Delete(folder, true);
    }

    private IFocuserConsumer Nina => Assert.Single(rig.Focuser.Consumers);

    private JsonObject Topic()
    {
        time.Advance(TimeSpan.FromSeconds(1));
        return JsonNode.Parse(state.GetStateJson())!["topics"]!["autofocus"]!.AsObject();
    }

    /// <summary>At this minute of the hour; the clock begins at half past nine.</summary>
    private void At(int minute) => time.Advance(ManualTimeProvider.Start.AddMinutes(minute - 30) - time.GetUtcNow().UtcDateTime);

    private void Log(string level, string message, string file = "AutoFocusVM.cs", TimeSpan? ago = null) => host.Log(Line(level, message, file, ago));

    private string Line(string level, string message, string file = "AutoFocusVM.cs", TimeSpan? ago = null) =>
        (time.GetUtcNow().LocalDateTime - (ago ?? TimeSpan.Zero)).ToString("yyyy-MM-ddTHH:mm:ss.ffff", CultureInfo.InvariantCulture)
        + $"|{level}|{file}|StartAutoFocus|715|{message}";

    private void Measure(double position, double value) => Nina.NewAutoFocusPoint(new DataPoint(position, value));

    private void Succeed(double position = 12003, string filter = "L") =>
        Nina.UpdateEndAutoFocusRun(new AutoFocusInfo(4.75, position, filter, time.GetUtcNow().LocalDateTime));

    /// <summary>As NINA writes it, with its own classes.</summary>
    private AutoFocusReport Report(DateTime? at = null) => new()
    {
        Timestamp = (at ?? time.GetUtcNow().UtcDateTime).ToLocalTime(),
        Temperature = 4.75,
        Filter = "L",
        Method = "STARHFR",
        Fitting = "HYPERBOLIC",
        Duration = TimeSpan.FromMinutes(3),
        InitialFocusPoint = new() { Position = 12050 },
        PreviousFocusPoint = new() { Position = double.NaN, Value = double.NaN },
        CalculatedFocusPoint = new() { Position = 12003, Value = 2.10132 },
        MeasurePoints = [new() { Position = 11900, Value = 4.0125, Error = 0.3512 }, new() { Position = 12000, Value = 2.105, Error = 0.2001 }, new() { Position = 12100, Value = 3.95123, Error = 0.33771 }],
        Intersections = new()
        {
            HyperbolicMinimum = new() { Position = 12003, Value = 2.10132 },
            QuadraticMinimum = new() { Position = 12001, Value = 2.105 },
            GaussianMaximum = new() { Position = 11998, Value = 3.9001 },
            TrendLineIntersection = new() { Position = 12002, Value = 1.9875 }
        },
        Fittings = new()
        {
            Hyperbolic = "y = 2.1013 * cosh(asinh((12003.25 - x) / 61.5))",
            Quadratic = "y = 0.0001877 * x^2 + -4.5052 * x + 27033.3",
            Gaussian = "y = 0.1 * exp(-1 * (x - 11998) * (x - 11998) / (2 * -9.1 * -9.1)) + 3.8",
            LeftTrend = "y = -0.0190 * x + 230.1",
            RightTrend = "y = 0.0184 * x + -218.8"
        },
        RSquares = new() { Hyperbolic = 0.9987, Quadratic = 0.9654, LeftTrend = 0.9912, RightTrend = 0.9804 }
    };

    private void Write(AutoFocusReport report, string name = "a.json", DateTime? changed = null)
    {
        string path = Path.Combine(folder, name);
        File.WriteAllText(path, Newtonsoft.Json.JsonConvert.SerializeObject(report));
        File.SetLastWriteTimeUtc(path, changed ?? time.GetUtcNow().UtcDateTime);
        host.Report = ReadNewest();
    }

    private AutofocusReport ReadNewest() => AutofocusReport.ReadNewest(folder, time.GetUtcNow().UtcDateTime);

    [Fact]
    public void Without_a_run_there_is_nothing_to_tell()
    {
        source.Start();
        ContractFixtures.AssertMatches("topics/autofocus.none.json", Topic().ToJsonString());
        for (int i = 0; i < 20; i++) Topic();
        // The folder is not gone through twice a second, nor the log
        Assert.Equal(1, host.ReportReads);
        Assert.Equal(0, host.CatchUps);
        Assert.Empty(log);
    }

    [Fact]
    public void A_run_grows_point_by_point()
    {
        source.Start();
        host.SequenceFocusing = SequenceFocus.Yes;
        host.Request = "app"; // forgotten by somebody; whoever is at it knows better
        Nina.AutoFocusRunStarting();
        Assert.Equal("""{"startedAt":"2026-12-25T21:30:00Z","startedBy":"sequence","attempt":1,"points":[]}""", Topic()["run"]!.ToJsonString());
        Measure(12200, 0);
        Measure(12100, 3.95123);
        Measure(12150, 5.20466);
        ContractFixtures.AssertMatches("topics/autofocus.running.json", Topic().ToJsonString());
        Measure(12200, double.NaN);
        Assert.Equal("""{"position":12200}""", Topic()["run"]!["points"]![2]!.ToJsonString());
    }

    [Fact]
    public void A_success_is_shown_with_the_curve_of_its_report()
    {
        source.Start();
        host.Request = "app";
        Nina.AutoFocusRunStarting();
        Topic();
        Measure(12000, 2);
        At(33);
        Write(Report());
        Succeed();
        ContractFixtures.AssertMatches("topics/autofocus.succeeded.json", Topic().ToJsonString());
        Assert.Empty(log);
    }

    [Fact]
    public void A_report_that_is_late_or_not_complete_yet_is_added_later()
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        Measure(12000, 2.1);
        Write(Report(ManualTimeProvider.Start.AddDays(-1))); // the one of yesterday
        At(33);
        Succeed();
        JsonNode result = Topic()["lastRun"]!;
        Assert.Equal("succeeded", (string)result["result"]!);
        Assert.Equal(12003, (double)result["position"]!);
        Assert.Equal("""[{"position":12000,"value":2.1}]""", result["points"]!.ToJsonString());
        Assert.Null(result["fits"]);
        host.ReportFails = new IOException("in use");
        Topic();
        host.ReportFails = null;
        Write(Report());
        Assert.NotNull(Topic()["lastRun"]!["fits"]);
        Assert.Empty(log);
        int reads = host.ReportReads;
        Topic();
        Assert.Equal(reads, host.ReportReads);
    }

    [Fact]
    public void A_report_that_never_becomes_readable_only_costs_the_curve()
    {
        source.Start();
        host.ReportFails = new IOException("damaged");
        Nina.AutoFocusRunStarting();
        Succeed();
        for (int i = 0; i < 20; i++) Topic();
        Assert.Equal("succeeded", (string)Topic()["lastRun"]!["result"]!);
        Assert.Equal(1, log.Count(line => line.Contains("damaged")));
        Assert.InRange(host.ReportReads, 5, 15);
    }

    [Fact]
    public void A_cancellation_is_only_found_in_the_log()
    {
        source.Start();
        host.Request = "app";
        Nina.AutoFocusRunStarting();
        Topic();
        At(33);
        Log("WARNING", "AutoFocus cancelled");
        Log("WARNING", NotCompleted);
        ContractFixtures.AssertMatches("topics/autofocus.canceled.json", Topic().ToJsonString());
    }

    [Fact]
    public void A_failure_tells_the_reason_given_before_the_end()
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        Measure(12100, 3.95123);
        Measure(12150, 5.20466);
        At(33);
        Log("ERROR", Outside);
        Assert.True((bool)Topic()["running"]!);
        // The clock of the test went on for the topic above
        time.ClockSetBy = ManualTimeProvider.Start.AddMinutes(3) - time.GetUtcNow().UtcDateTime;
        Log("WARNING", NotCompleted);
        ContractFixtures.AssertMatches("topics/autofocus.failed.json", Topic().ToJsonString());
    }

    [Fact]
    public void Of_a_failed_run_the_points_count_but_not_the_position()
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        At(33);
        Write(Report());
        Log("WARNING", NotCompleted);
        JsonNode result = Topic()["lastRun"]!;
        Assert.Equal(3, result["points"]!.AsArray().Count);
        Assert.NotNull(result["fits"]);
        Assert.Null(result["position"]);
        Assert.Null(result["value"]);
        Assert.Equal(12050, (double)result["initialPosition"]!);
    }

    [Fact]
    public void Of_a_canceled_run_neither()
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        Measure(12100, 4);
        At(33);
        // Rejected, and stopped while the focuser moves back
        Write(Report());
        Log("WARNING", "AutoFocus cancelled");
        JsonNode result = Topic()["lastRun"]!;
        Assert.Equal("canceled", (string)result["result"]!);
        Assert.Equal(3, result["points"]!.AsArray().Count);
        Assert.Null(result["position"]);
        Assert.Null(result["value"]);
    }

    [Fact]
    public void A_report_of_the_future_is_not_that_of_the_run()
    {
        // The clock was set back since
        Write(Report(ManualTimeProvider.Start.AddHours(2)), "future.json", ManualTimeProvider.Start.AddHours(2));
        source.Start();
        Topic();
        Nina.AutoFocusRunStarting();
        Measure(12000, 2);
        Succeed(11111, "Ha");
        JsonNode result = Topic()["lastRun"]!;
        Assert.Equal(11111, (double)result["position"]!);
        Assert.Null(result["value"]);
        Assert.Null(result["fits"]);
        Assert.Single(result["points"]!.AsArray());

        // The one that belongs to it is found, although it is not the newest
        Write(Report(), "own.json");
        Assert.Equal(2.1013, (double)Topic()["lastRun"]!["value"]!);
    }

    [Theory]
    [InlineData("ERROR|Hyperbolic fit failed", "WARNING|New focus point HFR 5.000 is significantly worse than original HFR 2.000", 1)]
    [InlineData("ERROR|" + Outside, "ERROR|Hyperbolic fit failed", 0)]
    [InlineData("ERROR|Hyperbolic fit failed", "WARNING|No stars detected in step 3. Setting a high stddev to ignore the point.", 0)]
    [InlineData("ERROR|Too many failed points (3)", "WARNING|Failed assessing HFR at the final focus point for Region 0: x", 1)]
    public void The_reason_is_what_NINA_gives_up_for(string first, string second, int reason)
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        string[] said = [first, second];
        // As on PINS, where the path of a plugin built on Windows is not cut down to the name
        foreach (string line in said) Log(line.Split('|')[0], line.Split('|')[1], @"D:\a\hocus-focus\AutoFocus\AutoFocusEngine.cs");
        Log("WARNING", NotCompleted);
        Assert.Equal(said[reason].Split('|')[1], (string)Topic()["lastRun"]!["message"]!);
    }

    [Fact]
    public void An_error_without_consequences_does_not_make_an_unseen_end_a_failure()
    {
        host.HocusFocusing = true;
        source.Start();
        Topic();
        Log("ERROR", "Hyperbolic fit failed");
        host.HocusFocusing = false;
        for (int i = 0; i < 3; i++) Topic();
        JsonNode result = Topic()["lastRun"]!;
        Assert.Null(result["result"]);
        Assert.Null(result["message"]);
    }

    [Theory]
    [InlineData("Failure during AutoFocus", "AutoFocusVM.cs", "System.Exception: Camera gone", "System.Exception: Camera gone")]
    [InlineData("Failure during AutoFocus", "AutoFocusEngine.cs", null, "Failure during AutoFocus")]
    [InlineData("AutoFocus timed out after 600 seconds", "AutoFocusEngine.cs", null, "AutoFocus timed out after 600 seconds")]
    public void An_exception_is_a_failure_with_its_text(string line, string file, string? next, string message)
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        Log("ERROR", line, file);
        if (next != null)
        {
            host.Log(next);
            host.Log("   at NINA.WPF.Base.ViewModel.AutoFocus.AutoFocusVM.StartAutoFocus()");
        }
        Log("WARNING", NotCompleted);
        JsonNode result = Topic()["lastRun"]!;
        Assert.Equal("failed", (string)result["result"]!);
        Assert.Equal(message, (string)result["message"]!);
    }

    [Theory]
    [InlineData("Potentially bad auto-focus. Reattempting.")]
    [InlineData("Hyperbolic R² below threshold (0.5 < 0.7), re-attempting once.")]
    public void Another_attempt_measures_from_the_beginning(string line)
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        Measure(12000, 2);
        Measure(12100, 3);
        Log("ERROR", Outside);
        Write(Report());
        At(31);
        Log("WARNING", "Autofocus: " + line);
        // The log is read a moment later, the first point of the new attempt may be there before
        At(32);
        Measure(12100, 4);
        Log("WARNING", "Autofocus: " + line, ago: TimeSpan.FromSeconds(30));
        JsonNode run = Topic()["run"]!;
        Assert.Equal(3, (int)run["attempt"]!);
        Assert.Equal("""[{"position":12100,"value":4}]""", run["points"]!.ToJsonString());

        // Neither the report nor the reason of the first attempt belongs to the end of the last one
        Log("WARNING", NotCompleted);
        JsonNode result = Topic()["lastRun"]!;
        Assert.Equal(NotCompleted, (string)result["message"]!);
        Assert.Null(result["fits"]);
    }

    [Fact]
    public void A_second_measurement_replaces_the_first()
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        Measure(12000, 2);
        Measure(12000, 3);
        Assert.Equal("""[{"position":12000,"value":3}]""", Topic()["run"]!["points"]!.ToJsonString());
    }

    [Fact]
    public void Lines_that_do_not_concern_the_run_do_not_end_it()
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        Log("WARNING", "AutoFocus cancelled", ago: TimeSpan.FromSeconds(5)); // of the run before, read late
        Log("INFO", "AutoFocus cancelled");
        Log("ERROR", "Failure during plate solve");
        Log("ERROR", "The user's notes: AutoFocus cancelled|or not");
        host.Log("AutoFocus cancelled");
        host.Log("a|b|AutoFocus cancelled|d|e|AutoFocus cancelled");
        host.Log("");
        Assert.True((bool)Topic()["running"]!);

        // The clock was set back by hours: then the line is that of this run
        Log("WARNING", "AutoFocus cancelled", ago: TimeSpan.FromHours(2));
        Assert.Equal("canceled", (string)Topic()["lastRun"]!["result"]!);
        // Without a run nothing ends
        string before = Topic().ToJsonString();
        Log("WARNING", NotCompleted);
        Assert.Equal(before, Topic().ToJsonString());
    }

    [Theory]
    [InlineData(true, false, "sequence")]
    [InlineData(false, true, null)]
    public void A_run_that_was_there_before_the_plugin_is_seen(bool sequence, bool hocusFocus, string? by)
    {
        host.SequenceFocusing = sequence ? SequenceFocus.Yes : SequenceFocus.No;
        host.HocusFocusing = hocusFocus;
        source.Start();
        JsonNode topic = Topic();
        Assert.True((bool)topic["running"]!);
        Assert.Null(topic["run"]!["startedAt"]);
        Assert.Equal(by, (string?)topic["run"]!["startedBy"]);

        // Its end was not seen by anybody
        host.SequenceFocusing = SequenceFocus.No;
        host.HocusFocusing = false;
        Assert.True((bool)Topic()["running"]!);
        topic = Topic();
        Assert.False((bool)topic["running"]!);
        Assert.Null(topic["lastRun"]!["result"]);
        Assert.NotNull(topic["lastRun"]!["endedAt"]);
    }

    [Fact]
    public void The_builtin_one_started_by_hand_is_seen_with_its_next_point()
    {
        source.Start();
        Assert.False((bool)Topic()["running"]!);
        Measure(12000, 2);
        Assert.True((bool)Topic()["running"]!);
        // Nothing shows it at work, which does not mean that it is over
        for (int i = 0; i < 100; i++) Topic();
        Assert.True((bool)Topic()["running"]!);
        Succeed();
        Assert.Equal("succeeded", (string)Topic()["lastRun"]!["result"]!);
    }

    [Fact]
    public void A_gap_between_the_instruction_and_the_end_does_not_end_it()
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        for (int i = 0; i < 10; i++)
        {
            host.HocusFocusing = i % 2 == 0;
            Assert.True((bool)Topic()["running"]!);
        }
    }

    [Fact]
    public void The_report_of_a_run_before_the_plugin_is_its_last_run_without_a_result()
    {
        Write(Report(ManualTimeProvider.Start.AddHours(-3)));
        source.Start();
        JsonNode result = Topic()["lastRun"]!;
        Assert.Null(result["result"]);
        Assert.Null(result["startedAt"]);
        Assert.Equal("2026-12-25T18:30:00Z", (string)result["endedAt"]!);
        Assert.Equal(12003, (double)result["position"]!);
        Assert.Equal(4.75, (double)result["temperature"]!);
        Assert.Equal("L", (string)result["filter"]!);
    }

    [Fact]
    public void A_run_whose_end_got_lost_ends_with_the_next_one()
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        Measure(12000, 2);
        Topic();
        Nina.AutoFocusRunStarting();
        JsonNode topic = Topic();
        Assert.Empty(topic["run"]!["points"]!.AsArray());
        // Nobody knows how
        Assert.Null(topic["lastRun"]!["result"]);
        Assert.Null(topic["lastRun"]!["message"]);

        // Unless a reason was given
        Log("ERROR", Outside);
        Nina.AutoFocusRunStarting();
        JsonNode result = Topic()["lastRun"]!;
        Assert.Equal("failed", (string)result["result"]!);
        Assert.Equal(Outside, (string)result["message"]!);
    }

    [Theory]
    [InlineData("WARNING", "AutoFocus cancelled", "canceled", null)]
    [InlineData("WARNING", NotCompleted, "failed", NotCompleted)]
    [InlineData("ERROR", "Failure during AutoFocus", "failed", "System.Exception: Camera gone")]
    public void The_line_about_a_lost_end_is_read_after_the_next_start(string level, string message, string result, string? told)
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        time.Advance(TimeSpan.FromSeconds(10));
        string line = Line(level, message);
        time.Advance(TimeSpan.FromSeconds(1));
        Nina.AutoFocusRunStarting();
        Assert.Null(Topic()["lastRun"]!["result"]);
        host.Log(line);
        if (level == "ERROR") host.Log("System.Exception: Camera gone");
        JsonNode topic = Topic();
        Assert.True((bool)topic["running"]!);
        Assert.Equal(result, (string)topic["lastRun"]!["result"]!);
        Assert.Equal(told, (string?)topic["lastRun"]!["message"]);
        // Only the first word counts
        host.Log(line.Replace(message, "AutoFocus timed out after 1"));
        Assert.Equal(topic["lastRun"]!.ToJsonString(), Topic()["lastRun"]!.ToJsonString());
    }

    /// <summary>Hocus Focus reports the exposures that were under way when it was stopped.</summary>
    [Theory]
    [InlineData("AutoFocus cancelled")]
    [InlineData(NotCompleted)]
    public void A_point_after_the_end_starts_nothing(string end)
    {
        source.Start();
        host.Request = "app";
        host.HocusFocusing = true;
        Nina.AutoFocusRunStarting();
        Measure(12000, 2);
        Topic();
        Log("WARNING", end);
        string before = Topic().ToJsonString();
        Assert.Contains("\"running\":false", before);
        Measure(12010, 0);
        Log("WARNING", NotCompleted);
        Assert.Equal(before, Topic().ToJsonString());
        host.HocusFocusing = false;
        for (int i = 0; i < 10; i++) Assert.Equal(before, Topic().ToJsonString());
    }

    [Fact]
    public void Nor_does_one_after_the_end_of_a_run_from_before_the_plugin()
    {
        source.Start();
        Topic();
        Measure(12000, 2);
        JsonNode run = Topic()["run"]!;
        Assert.Null(run["startedBy"]);
        Log("WARNING", "AutoFocus cancelled");
        Measure(12010, 0);
        Assert.Equal("canceled", (string)Topic()["lastRun"]!["result"]!);
        Assert.False((bool)Topic()["running"]!);
    }

    [Fact]
    public void The_log_is_followed_more_closely_during_a_run()
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        for (int i = 0; i < 10; i++) Topic();
        Assert.Equal(2, host.CatchUps);
    }

    [Fact]
    public void A_broken_sequence_does_not_stop_it()
    {
        host.SequenceFails = new InvalidOperationException("driver gone");
        source.Start();
        Nina.AutoFocusRunStarting();
        for (int i = 0; i < 3; i++) Assert.True((bool)Topic()["running"]!);
        Assert.Contains("driver gone", Assert.Single(log));
    }

    [Fact]
    public void Without_NINAs_focuser_it_is_an_error_until_it_is_there()
    {
        rig.Focuser.RegisterFails = true;
        source.Start();
        ContractFixtures.AssertMatches("topics/autofocus.error.json", Topic().ToJsonString());
        Topic();
        Assert.Single(log);
        rig.Focuser.RegisterFails = false;
        ContractFixtures.AssertMatches("topics/autofocus.none.json", Topic().ToJsonString());
        Topic();
        Assert.Equal(1, rig.Focuser.ConsumerCount);
        Assert.Equal(1, host.Listeners);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Nothing_stays_registered(bool unregisterFails)
    {
        source.Start();
        IFocuserConsumer nina = Nina;
        rig.Focuser.UnregisterFails = unregisterFails;
        string before = Topic().ToJsonString();
        source.Dispose();
        source.Dispose();
        Assert.Equal(unregisterFails ? 1 : 0, rig.Focuser.ConsumerCount);
        Assert.Equal(unregisterFails ? 1 : 0, log.Count);
        Assert.Equal(0, host.Listeners);
        nina.AutoFocusRunStarting();
        Assert.Equal(before, Topic().ToJsonString());
    }

    [Fact]
    public void Only_the_newest_report_of_a_sensible_size_is_read()
    {
        Assert.Null(AutofocusReport.ReadNewest(Path.Combine(folder, "none"), ManualTimeProvider.Start));
        Assert.Null(ReadNewest());
        AutoFocusReport newer = Report();
        newer.Filter = "Ha";
        Write(newer, "a.json", ManualTimeProvider.Start);
        Write(Report(), "b.json", ManualTimeProvider.Start.AddMinutes(-1));
        File.WriteAllText(Path.Combine(folder, "c.txt"), "no report");
        Assert.Equal("Ha", ReadNewest()!.Filter);
        // While NINA writes it
        using (new FileStream(Path.Combine(folder, "a.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) Assert.NotNull(ReadNewest());
        File.WriteAllText(Path.Combine(folder, "a.json"), new string(' ', 1100 * 1024));
        File.SetLastWriteTimeUtc(Path.Combine(folder, "a.json"), ManualTimeProvider.Start);
        Assert.Null(ReadNewest());
    }

    [Fact]
    public void A_report_with_nothing_but_the_points_has_no_curves_and_no_NaN()
    {
        AutoFocusReport report = Report();
        report.Fittings = new() { Hyperbolic = "", RightTrend = "y = x" };
        report.RSquares = new() { LeftTrend = double.NaN, RightTrend = double.PositiveInfinity };
        report.Temperature = double.NaN;
        report.Intersections = null;
        report.InitialFocusPoint.Value = 2.5;
        Write(report);
        source.Start();
        JsonNode result = Topic()["lastRun"]!;
        Assert.Equal("""{"trendLines":{"rightFormula":"y = x"}}""", result["fits"]!.ToJsonString());
        Assert.Equal(2.5, (double)result["initialValue"]!);
        Assert.Null(result["temperature"]);
        Assert.DoesNotContain("NaN", result.ToJsonString());
    }

    [Fact]
    public void Fifty_points_stay_small_and_their_number_has_a_limit()
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        for (int i = 0; i < 50; i++) Measure(12000.25 + i, 2.123456 + i);
        string running = Topic().ToJsonString();
        AutoFocusReport report = Report();
        report.MeasurePoints = Enumerable.Range(0, 50).Select(i => new FocusPoint { Position = 12000.25 + i, Value = 2.123456 + i, Error = 0.123456 }).ToList();
        Write(report);
        Succeed();
        string finished = Topic().ToJsonString();
        output.WriteLine($"running {running.Length}, finished {finished.Length}");
        Assert.InRange(running.Length, 1000, 2500);
        Assert.InRange(finished.Length, 2000, 4500);

        Nina.AutoFocusRunStarting();
        for (int i = 0; i < 300; i++) Measure(i, 1);
        JsonArray points = Topic()["run"]!["points"]!.AsArray();
        Assert.Equal(200, points.Count);
        Assert.Equal(299, (double)points[^1]!["position"]!);
    }

    [Fact]
    public void A_long_message_is_cut()
    {
        source.Start();
        Nina.AutoFocusRunStarting();
        Log("ERROR", "Failure during AutoFocus");
        host.Log("System.Exception: " + new string('x', 5000));
        Assert.Equal(300, ((string)Topic()["lastRun"]!["message"]!).Length);
    }

    [Theory]
    [InlineData(null, "sequence")]
    [InlineData("app", "app")]
    public void During_a_flip_it_is_the_sequence_if_nobody_else_asked(string? request, string by)
    {
        host.SequenceFocusing = SequenceFocus.Perhaps;
        source.Start();
        // A flip has many steps
        Assert.False((bool)Topic()["running"]!);
        host.Request = request;
        Nina.AutoFocusRunStarting();
        Assert.Equal(by, (string)Topic()["run"]!["startedBy"]!);

        // It cannot last longer than the flip
        for (int i = 0; i < 20; i++) Assert.True((bool)Topic()["running"]!);
        host.SequenceFocusing = SequenceFocus.No;
        for (int i = 0; i < 3; i++) Topic();
        Assert.False((bool)Topic()["running"]!);
    }

    /// <summary>What the requests of the plugin leave behind for the run that follows.</summary>
    [Fact]
    public void A_request_belongs_to_one_run_only()
    {
        DataContainer.RequestAutofocus("filterOffsets");
        Assert.Equal("filterOffsets", DataContainer.TakeAutofocusRequest());
        Assert.Null(DataContainer.TakeAutofocusRequest());
        DataContainer.RequestAutofocus("app");
        DataContainer.RequestAutofocus(null!);
        Assert.Null(DataContainer.TakeAutofocusRequest());
    }

    private SequenceFocus Focus(FakeSequencer sequencer) => new AutofocusHost(MediatorsScope.Create(sequencer.Mediator), folder).IsSequenceFocusing();

    private RunAutofocus Instruction(SequenceEntityStatus status) =>
        new(rig.Profile, null, rig.Camera.Mediator, rig.FilterWheel.Mediator, rig.Focuser.Mediator, null) { Status = status };

    [Fact]
    public void The_host_finds_the_instruction_of_a_running_sequence()
    {
        var sequencer = new FakeSequencer(FakeSequencer.Empty());
        Assert.Equal(SequenceFocus.No, Focus(sequencer));
        // As every item does while it runs, also in a container a plugin keeps to itself
        sequencer.Root!.AddRunningItem(Instruction(SequenceEntityStatus.RUNNING));
        Assert.Equal(SequenceFocus.Yes, Focus(sequencer));
        Assert.Equal(SequenceFocus.No, new AutofocusHost(MediatorsScope.Create(), folder).IsSequenceFocusing());
        Assert.Null(new AutofocusHost(MediatorsScope.Create(), folder).ReadReport());
    }

    /// <summary>NINA's own trigger and instruction; only the autofocus itself is a fake.</summary>
    [Fact]
    public async Task The_autofocus_of_a_trigger_is_that_of_the_sequence()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource<AutoFocusReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var autofocus = InterfaceFake.Create<IAutoFocusVM>((m, _) =>
        {
            if (m.Name != "StartAutoFocus") return null;
            entered.SetResult();
            return goOn.Task;
        });
        rig.Camera.Info.Connected = rig.Focuser.Info.Connected = true;
        var trigger = new AutofocusAfterExposures(rig.Profile, InterfaceFake.Create<IImageHistoryVM>((_, _) => null),
            InterfaceFake.Create<ICameraMediator>((m, _) => m.Name == "GetInfo" ? rig.Camera.Info : null), rig.FilterWheel.Mediator,
            InterfaceFake.Create<IFocuserMediator>((m, _) => m.Name == "GetInfo" ? rig.Focuser.Info : null),
            InterfaceFake.Create<IAutoFocusVMFactory>((m, _) => m.Name == "Create" ? autofocus : null),
            InterfaceFake.Create<ISafetyMonitorMediator>((m, _) => m.Name == "GetInfo" ? rig.SafetyMonitor.Info : null));
        ((RunAutofocus)trigger.TriggerRunner.Items[0]).WindowServiceFactory = InterfaceFake.Create<IWindowServiceFactory>((_, _) =>
            InterfaceFake.Create<IWindowService>((_, _) => null));
        var sequencer = new FakeSequencer(FakeSequencer.Empty());
        var root = (SequenceRootContainer)sequencer.Root!;
        root.Add(trigger);
        Assert.Equal(SequenceFocus.No, Focus(sequencer));

        Task run = trigger.Run((ISequenceContainer)root.Items[1], new Progress<ApplicationStatus>(), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        // The reason why it has to be looked for
        Assert.Empty(root.GetCurrentRunningItems());
        Assert.Equal(SequenceFocus.Yes, Focus(sequencer));

        // Seen by a plugin that is started in the middle
        var real = new AutofocusHost(MediatorsScope.Create(sequencer.Mediator), folder);
        using (var started = new AutofocusSource(rig.Focuser.Mediator, real, state, log.Add, time))
        {
            started.Start();
            Assert.Equal("sequence", (string)Topic()["run"]!["startedBy"]!);
        }

        goOn.SetResult(new AutoFocusReport());
        await run;
        Assert.Equal(SequenceFocus.No, Focus(sequencer));
    }

    [Fact]
    public void It_is_found_in_a_container_of_a_trigger_of_a_container()
    {
        var sequencer = new FakeSequencer(FakeSequencer.Empty());
        var area = (SequenceContainer)sequencer.Root!.Items[1];
        var trigger = new PlainTrigger { Status = SequenceEntityStatus.RUNNING };
        var inner = new SequentialContainer { Status = SequenceEntityStatus.RUNNING };
        RunAutofocus instruction = Instruction(SequenceEntityStatus.RUNNING);
        trigger.TriggerRunner.Add(inner);
        area.Add(trigger);
        // Not through Add: there it would check the rig
        ((System.Collections.IList)inner.Items).Add(instruction);
        Assert.Equal(SequenceFocus.No, Focus(sequencer)); // the area does not run
        area.Status = SequenceEntityStatus.RUNNING;
        Assert.Equal(SequenceFocus.Yes, Focus(sequencer));
        trigger.Status = SequenceEntityStatus.FINISHED;
        Assert.Equal(SequenceFocus.No, Focus(sequencer));
        trigger.Status = SequenceEntityStatus.RUNNING;
        instruction.Status = SequenceEntityStatus.FINISHED;
        Assert.Equal(SequenceFocus.No, Focus(sequencer));
    }

    [Fact]
    public void A_flip_may_contain_one()
    {
        var sequencer = new FakeSequencer(FakeSequencer.Empty());
        var flip = new MeridianFlipTrigger(rig.Profile, rig.Camera.Mediator, rig.Mount.Mediator, rig.Focuser.Mediator, null, null, null);
        ((System.Collections.IList)((SequenceContainer)sequencer.Root!).Triggers).Add(flip);
        Assert.Equal(SequenceFocus.No, Focus(sequencer));
        flip.Status = SequenceEntityStatus.RUNNING;
        Assert.Equal(SequenceFocus.Perhaps, Focus(sequencer));
    }

    /// <summary>From the file NINA writes to the listener, complete lines only.</summary>
    [Fact]
    public void The_host_hands_over_what_NINA_logs()
    {
        FieldInfo[] fields = new[] { "logPath", "logOffset", "partialLine" }
            .Select(name => typeof(BackgroundWorker).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!).ToArray();
        object?[] before = fields.Select(field => field.GetValue(null)).ToArray();
        string path = Path.Combine(folder, $"20261225-1.{Environment.ProcessId}-202612.log");
        File.WriteAllText(path, "of yesterday\n");
        var real = new AutofocusHost(MediatorsScope.Create(), folder);
        var lines = new List<string>();
        try
        {
            fields[0].SetValue(null, path);
            fields[1].SetValue(null, new FileInfo(path).Length);
            real.Logged += lines.Add;
            File.AppendAllText(path, "one\ntwo\nthr");
            real.CatchUpWithLog();
            Assert.Equal(["one", "two"], lines);
            real.Logged -= lines.Add;
            File.AppendAllText(path, "ee\n");
            real.CatchUpWithLog();
            Assert.Equal(2, lines.Count);
        }
        finally
        {
            for (int i = 0; i < fields.Length; i++) fields[i].SetValue(null, before[i]);
        }
    }
}
