using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using NINA.Core.Model;
using NINA.Plugin.Interfaces;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Integrations.Tppa;

/// <summary>
/// The topic <c>tppa</c>, also for an alignment that was started or stopped at the computer: TPPA's window is asked
/// or the instruction of a sequence whether it runs, the values come from the messages.
/// </summary>
internal sealed class TppaSource : ITopicSource, ISubscriber
{
    /// <summary>Enough for what comes between two reads; more would mean that TPPA hangs.</summary>
    private const int MaximumReceived = 200;

    /// <summary>Copied when it arrives, as TPPA may go on changing the object. Either of them is null.</summary>
    private sealed record Received(Guid? Alignment, ApplicationStatus Progress, TppaMeasurement Measurement);

    private readonly TppaPlugin plugin;
    private readonly IMessageBroker broker;
    private readonly Func<bool> isSequenceRunning;
    private readonly Action<string> logWarning;
    private readonly TimeProvider time;
    private readonly PollingSource polling;
    private readonly ConcurrentQueue<Received> received = new();
    private bool hasWarned;

    // Only touched by the read, of which there is one at a time
    private TppaTopic topic = new(TppaTopic.NotAvailable);
    private Guid? alignment, ended;

    public TppaSource(TppaPlugin plugin, IMessageBroker broker, Func<bool> isSequenceRunning, LiveState state, Action<string> logWarning, TimeProvider time = null)
    {
        this.plugin = plugin;
        this.broker = broker;
        this.isSequenceRunning = isSequenceRunning;
        this.logWarning = logWarning;
        this.time = time ?? TimeProvider.System;
        var read = new ForeignRead<TppaTopic>(Read, this.time);
        polling = new PollingSource("tppa", async () => await read.RunAsync().ConfigureAwait(false), state, logWarning, time);
    }

    /// <summary>At most half a second old.</summary>
    public TppaTopic Topic => topic;

    public Task RefreshAsync() => polling.RefreshAsync();

    public void Start()
    {
        try
        {
            broker?.Subscribe(TppaPlugin.AlignmentErrorMessage, this);
            broker?.Subscribe(TppaPlugin.ProgressMessage, this);
        }
        catch (Exception ex)
        {
            logWarning($"v3: the messages of TPPA cannot be heard: {ex}");
        }
        polling.Start();
    }

    public void Dispose()
    {
        polling.Dispose();
        try
        {
            broker?.Unsubscribe(TppaPlugin.AlignmentErrorMessage, this);
            broker?.Unsubscribe(TppaPlugin.ProgressMessage, this);
        }
        catch (Exception ex)
        {
            logWarning($"v3: the messages of TPPA are still heard: {ex}");
        }
    }

    /// <summary>On the thread of the alignment: it waits for this, so only store.</summary>
    public Task OnMessageReceived(IMessage message)
    {
        if (received.Count >= MaximumReceived || message.Content is not { } content) return Task.CompletedTask;
        try
        {
            if (message.Topic == TppaPlugin.AlignmentErrorMessage) received.Enqueue(new Received(message.CorrelationId, null, Measure(content)));
            else if (content is ApplicationStatus now)
            {
                received.Enqueue(new Received(message.CorrelationId, new ApplicationStatus { Status = now.Status, Progress = now.Progress, MaxProgress = now.MaxProgress }, null));
            }
        }
        catch (Exception ex)
        {
            // It would end the alignment
            if (!hasWarned) logWarning($"v3: a message of TPPA cannot be read: {ex}");
            hasWarned = true;
        }
        return Task.CompletedTask;
    }

    private TppaMeasurement Measure(object content)
    {
        return new TppaMeasurement(0, time.GetUtcNow().UtcDateTime)
        {
            AzimuthError = Number("AzimuthError"),
            AltitudeError = Number("AltitudeError"),
            TotalError = Number("TotalError"),
            AlignmentTolerance = Number("AlignmentTolerance"),
            InitialErrorLarge = Value("InitialErrorLarge") as bool?,
            InitialErrorHuge = Value("InitialErrorHuge") as bool?,
            DeclinationSpreadLarge = Value("DeclinationSpreadLarge") as bool?,
            DeclinationSpreadArcsec = Number("DeclinationSpreadArcsec"),
            NearEastWest = Value("NearEastWest") as bool?,
            DistanceToEastWest = Number("DistanceToEastWest")
        };

        object Value(string name) => content.GetType().GetProperty(name)?.GetValue(content);

        double? Number(string name) => Value(name) is double number && double.IsFinite(number) ? number : null;
    }

    private TppaTopic Read()
    {
        if (!plugin.Read().IsUsable)
        {
            received.Clear();
            return topic = new TppaTopic(TppaTopic.NotAvailable);
        }

        TppaRun run = plugin.ReadRun();
        TppaTopic now = topic.State == TppaTopic.NotAvailable ? new TppaTopic(TppaTopic.Idle) : topic;
        bool wasRunning = now.IsActive && !now.InSequence;
        bool isInSequence = !run.IsRunning && run.Instruction != null && isSequenceRunning();
        if (run.IsRunning && !wasRunning) now = Begin(inSequence: false);
        else if (isInSequence && !wasRunning && !now.InActiveSequence) now = Begin(inSequence: true);

        while (received.TryDequeue(out Received message))
        {
            // The last words of an alignment that is over
            if (!now.IsActive || message.Alignment == ended) continue;
            alignment = message.Alignment;
            now = message.Measurement is { } measurement
                ? now with { Last = measurement with { Number = (now.Last?.Number ?? 0) + 1 } }
                : now with { Status = string.IsNullOrEmpty(message.Progress.Status) ? null : message.Progress.Status, Progress = Fraction(message.Progress) };
        }

        if (wasRunning && !run.IsRunning) now = End(now, Result(run));
        else if (now.InActiveSequence && !isInSequence) now = End(now, null);
        else if (now.IsActive) now = now with { State = State(now, now.InSequence ? run.Instruction.IsPausing : run.IsPausing) };
        return topic = now;
    }

    private static string State(TppaTopic now, bool isPausing)
    {
        if (!isPausing) return TppaTopic.Running;
        return now.Status == "Paused" ? TppaTopic.Paused : TppaTopic.Pausing;
    }

    private static string Result(TppaRun run) => run.Status switch
    {
        "FINISHED" or "SKIPPED" => TppaTopic.Finished,
        "FAILED" => TppaTopic.Failed,
        _ => TppaTopic.Stopped
    };

    private TppaTopic Begin(bool inSequence)
    {
        ended = alignment;
        return new TppaTopic(TppaTopic.Running) { InSequence = inSequence, StartedAt = time.GetUtcNow().UtcDateTime };
    }

    private TppaTopic End(TppaTopic now, string result) => now with
    {
        State = TppaTopic.Idle, EndedAt = time.GetUtcNow().UtcDateTime, Result = result, Status = null, Progress = null
    };

    private static double? Fraction(ApplicationStatus status) =>
        status.Progress >= 0 && status.MaxProgress > 0 ? Math.Min(status.Progress / status.MaxProgress, 1) : null;
}
