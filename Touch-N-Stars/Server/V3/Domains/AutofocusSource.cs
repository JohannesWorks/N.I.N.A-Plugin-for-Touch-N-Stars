using System;
using System.Linq;
using System.Threading.Tasks;
using NINA.Equipment.Equipment.MyFocuser;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Core.Enum;
using NINA.Sequencer.Container;
using NINA.Sequencer.Interfaces;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.SequenceItem.Autofocus;
using NINA.Sequencer.Trigger;
using OxyPlot;
using TouchNStars.Server.Controllers;
using TouchNStars.Server.Infrastructure;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

internal enum SequenceFocus
{
    No,

    /// <summary>It is at something that may contain an autofocus, but does not tell.</summary>
    Perhaps,
    Yes
}

/// <summary>What the <c>autofocus</c> topic asks NINA for, apart from its broadcasts.</summary>
internal interface IAutofocusHost
{
    /// <summary>Whether a sequence is at an autofocus right now.</summary>
    SequenceFocus IsSequenceFocusing();

    /// <summary>Whether Hocus Focus is at work; false also if it is not there.</summary>
    bool IsHocusFocusing();

    /// <summary>Who asked for the run that has just started, null if nobody did through this plugin.</summary>
    string TakeRequest();

    /// <summary>The newest report, null if there is none.</summary>
    AutofocusReport ReadReport();

    /// <summary>Hands over what the log watcher may have missed.</summary>
    void CatchUpWithLog();

    event Action<string> Logged;
}

internal sealed class AutofocusHost(Mediators nina, string reportFolder) : IAutofocusHost
{
    public SequenceFocus IsSequenceFocusing()
    {
        var root = SequenceController.FindMainContainer(nina.Sequence);
        if (root == null) return SequenceFocus.No;
        return root.GetCurrentRunningItems().Any(item => item is RunAutofocus) ? SequenceFocus.Yes : FindFocus(root);
    }

    /// <summary>NINA's list of running items does not have those most triggers run, as they do not belong to the sequence.</summary>
    private static SequenceFocus FindFocus(ISequenceContainer container)
    {
        SequenceFocus found = SequenceFocus.No;
        if (container is SequenceContainer own)
        {
            foreach (ISequenceTrigger trigger in own.GetTriggersSnapshot())
            {
                if (trigger.Status != SequenceEntityStatus.RUNNING) continue;
                // Focuses after the flip without an instruction, if the profile says so
                if (trigger is IMeridianFlipTrigger) found = SequenceFocus.Perhaps;
                if (trigger is SequenceTrigger { TriggerRunner: { } runner }) found = Max(found, FindFocus(runner));
            }
        }
        foreach (ISequenceItem item in container.GetItemsSnapshot())
        {
            if (found == SequenceFocus.Yes) break;
            if (item.Status != SequenceEntityStatus.RUNNING) continue;
            if (item is RunAutofocus) return SequenceFocus.Yes;
            if (item is ISequenceContainer child) found = Max(found, FindFocus(child));
        }
        return found;
    }

    private static SequenceFocus Max(SequenceFocus one, SequenceFocus other) => one > other ? one : other;

    public bool IsHocusFocusing() => FilterOffsetController.IsHocusFocusAutoFocusInProgress() == true;

    public string TakeRequest() => DataContainer.TakeAutofocusRequest();

    public AutofocusReport ReadReport() => AutofocusReport.ReadNewest(reportFolder, DateTime.UtcNow);

    public void CatchUpWithLog() => BackgroundWorker.CatchUp();

    public event Action<string> Logged
    {
        add => BackgroundWorker.LineRead += value;
        remove => BackgroundWorker.LineRead -= value;
    }
}

/// <summary>
/// Feeds the <c>autofocus</c> topic. The callbacks of NINA only note down what happened; everything that takes time, such
/// as reading the report, is done on the thread of the poll.
/// </summary>
internal sealed class AutofocusSource : ITopicSource, IFocuserConsumer
{
    /// <summary>How many polls to wait for the report of a run: NINA writes it before the end, but may be late.</summary>
    private const int ReportAttempts = 10;
    private const int PollsPerCatchUp = 10;
    private static readonly TimeSpan LongestRun = TimeSpan.FromMinutes(30);

    private readonly IFocuserMediator focuser;
    private readonly IAutofocusHost host;
    private readonly Action<string> logWarning;
    private readonly AutofocusRuns runs;
    private readonly PollingSource source;
    private readonly TimeProvider time;
    private readonly object gate = new();
    private bool registered;
    private bool disposed;

    // Only used by the poll, which never runs twice at the same time
    private bool looked;
    private bool sequenceFailed;
    private int originKnownOf;
    private int ended;
    private int reportAttempts = 1;
    private int polls;
    private long publishedVersion = -1;
    private AutofocusTopic published;

    public AutofocusSource(IFocuserMediator focuser, IAutofocusHost host, LiveState state, Action<string> logWarning, TimeProvider time = null)
    {
        this.focuser = focuser;
        this.host = host;
        this.logWarning = logWarning;
        this.time = time ?? TimeProvider.System;
        runs = new AutofocusRuns(this.time);
        source = new PollingSource("autofocus", () => Task.FromResult<object>(Read()), state, logWarning, time);
    }

    /// <summary>
    /// A run that was seen to begin and not to end. An old one does not count: with a log that leaves warnings out the
    /// end of a failed run is never seen.
    /// </summary>
    public bool IsRunning => runs.Read().Run is { } run && !(time.GetUtcNow() - run.StartedAt > LongestRun);

    /// <summary>How many runs have begun so far.</summary>
    public int Started => runs.Started;

    /// <summary>
    /// For whoever has started a run and knows that it is over. Otherwise the end of one without success only shows in the
    /// log, which may be set to leave it out.
    /// </summary>
    /// <param name="before">What <see cref="Started"/> was before the run.</param>
    /// <returns>False if it was seen and did not succeed.</returns>
    public bool Finish(int before, bool canceled)
    {
        host.CatchUpWithLog();
        return runs.Finish(before, canceled);
    }

    public void Start()
    {
        try
        {
            Register();
        }
        catch (Exception)
        {
            // The poll tries again and reports it
        }
        source.Start();
    }

    public void Dispose()
    {
        source.Dispose();
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (!registered) return;
        }
        // One after the other: a failure of one must not leave the other registered
        Try(() => focuser.RemoveConsumer(this));
        Try(() => host.Logged -= runs.Logged);
    }

    private void Try(Action leave)
    {
        try
        {
            leave();
        }
        catch (Exception ex)
        {
            logWarning($"v3: the topic 'autofocus' could not be unregistered: {ex}");
        }
    }

    private void Register()
    {
        lock (gate)
        {
            if (registered || disposed) return;
            focuser.RegisterConsumer(this);
            registered = true;
            host.Logged += runs.Logged;
        }
    }

    private AutofocusTopic Read()
    {
        Register();

        if (!looked || runs.Count.Run != 0)
        {
            SequenceFocus sequence = IsSequenceFocusing();
            bool hocusFocus = host.IsHocusFocusing();
            if (!looked && (sequence == SequenceFocus.Yes || hocusFocus)) runs.Join();
            looked = true;
            int run = runs.Count.Run;
            if (run != originKnownOf && run != 0)
            {
                originKnownOf = run;
                if (sequence != SequenceFocus.No) runs.StartedBy("sequence", sequence == SequenceFocus.Yes);
            }
            if (++polls % PollsPerCatchUp == 0) host.CatchUpWithLog();
            runs.Look(sequence != SequenceFocus.No || hocusFocus);
        }

        if (runs.Count.Ended is var now && now != ended)
        {
            ended = now;
            reportAttempts = ReportAttempts;
        }
        if (reportAttempts > 0) ReadReport();

        long version = runs.Version;
        if (version != publishedVersion)
        {
            published = runs.Read();
            publishedVersion = version;
        }
        return published;
    }

    /// <summary>A sequence that cannot be read is the problem of its own topic.</summary>
    private SequenceFocus IsSequenceFocusing()
    {
        try
        {
            return host.IsSequenceFocusing();
        }
        catch (Exception ex)
        {
            if (!sequenceFailed) logWarning($"v3: the sequence could not be asked for an autofocus: {ex.Message}");
            sequenceFailed = true;
            return SequenceFocus.No;
        }
    }

    private void ReadReport()
    {
        reportAttempts--;
        try
        {
            if (host.ReadReport() is { } report && runs.Reported(report)) reportAttempts = 0;
        }
        catch (Exception ex)
        {
            // Not complete yet, or damaged. The result is known without it, only the curve is missing.
            if (reportAttempts == 0) logWarning($"v3: the report of the autofocus could not be read: {ex.Message}");
        }
    }

    // NINA's autofocus waits for these

    public void AutoFocusRunStarting() => runs.Starting(host.TakeRequest());

    public void NewAutoFocusPoint(DataPoint dataPoint) => runs.Measured(dataPoint.X, dataPoint.Y);

    public void UpdateEndAutoFocusRun(AutoFocusInfo info) => runs.Succeeded(info.Position, info.Temperature, info.Filter);

    public void UpdateUserFocused(FocuserInfo info)
    {
    }

    public void UpdateDeviceInfo(FocuserInfo deviceInfo)
    {
    }
}
