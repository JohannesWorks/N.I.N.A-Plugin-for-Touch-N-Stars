using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using NINA.Astrometry;
using NINA.Core.Enum;
using NINA.Core.Utility;
using NINA.Sequencer;
using NINA.Sequencer.Conditions;
using NINA.Sequencer.Container;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.Trigger;
using NINA.Sequencer.Validations;
using TouchNStars.Server.Controllers;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <param name="Sequences">Relative to the folder of the profile, with '/' and without ".json", as loading takes them.</param>
internal sealed record AvailableSequences([property: JsonPropertyName("sequences")] IReadOnlyList<string> Sequences);

/// <summary>
/// The advanced sequencer. Its content is edited over <c>/api/sequence</c>; the two share the loading. Nothing in here
/// ever ends or changes a sequence by itself, also not when the client is gone.
/// </summary>
/// <param name="isMountAtWork">Whether a job moves the mount: the sequence would move it as well.</param>
internal sealed class SequenceCommands(Mediators nina, Jobs jobs, DriverCalls calls, OtherUsers others, INinaLog log, Func<bool> isMountAtWork)
{
    private const string Topic = "sequence";
    private const string StartCommand = Topic + ".start";
    public const string StopJob = Topic + ".stop";

    /// <summary>What runs may take its time: an autofocus moves everything back first.</summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromMinutes(30);

    /// <summary>NINA reads its templates before the first start.</summary>
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    /// <summary>Less than <see cref="StartLimit"/>. After that they are among the issues.</summary>
    private static readonly TimeSpan TemplatesWithin = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan LookInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>Where NINA writes why a sequence did not start; the second one for everything a button does.</summary>
    private static readonly string[] LogFiles = ["Sequence2VM.cs", "NotifyTaskCompletion.cs"];

    /// <summary>A file with a whole sequence begins with its type; the folder is also full of templates, targets and reports.</summary>
    private const string SequenceType = "NINA.Sequencer.Container.SequenceRootContainer";
    private const int HeadLength = 1024;

    private readonly ConnectErrors errors = new(log);
    private int stops;

    private ISequenceRootContainer Root => SequenceController.FindMainContainer(nina.Sequence);

    private bool IsRunning => nina.Sequence.IsAdvancedSequenceRunning();

    private static CommandResult NotReady => CommandResult.Failed(409, $"{Topic}.notReady", "NINA has not set up its sequencer yet");

    private static CommandResult Running => CommandResult.Failed(409, $"{Topic}.running", "The sequence is running");

    private static CommandResult StartCanceled => CommandResult.Failed(409, $"{Topic}.startCanceled", "The sequence was stopped before it began");

    private static CommandResult NotRunning => CommandResult.Failed(409, $"{Topic}.notRunning", "The sequence is not running");

    /// <summary>Answers when it really runs, or with the reason why it does not.</summary>
    public Task<CommandResult> StartAsync(bool skipValidation)
    {
        int before = Volatile.Read(ref stops);
        return Alone(StartCommand, StartLimit, async root =>
        {
            if (others.Refuse(Topic, RigDevices.Mount) is { } refusal) return refusal;
            if (jobs.UserOf(ProfileCommands.Topic) is { } user) return Jobs.Busy(Topic, $"{user} is running");
            if (isMountAtWork()) return Jobs.Busy(Topic, "The mount is still moving for another command");
            if (IsEmpty(root)) return CommandResult.Failed(409, $"{Topic}.empty", "There is nothing in the sequence");
            // NINA would not start, and not say so
            if (!nina.Camera.IsFreeToCapture(this)) return Jobs.Busy(Topic, "Something else in NINA takes pictures");
            // NINA would ask in a message box and wait for the answer
            if (!skipValidation)
            {
                await FillLinkedTemplates(root).ConfigureAwait(false);
                if (Issues(root) is { Count: > 0 } issues) return CommandResult.Failed(409, $"{Topic}.hasIssues", string.Join("; ", issues));
            }

            using ConnectErrors.Watch watch = errors.Listen(LogFiles);
            Task run = null;
            bool isStopped = false;
            // Together with the stop on one thread: either NINA has begun and can be canceled, or it does not begin any more
            SequenceController.OnUiThread(() =>
            {
                if (Volatile.Read(ref stops) != before) return;
                root.Status = SequenceEntityStatus.CREATED;
                run = nina.Sequence.StartAdvancedSequence(true);
                // On PINS there is no such thread: a stop from before NINA could be canceled went nowhere
                isStopped = Volatile.Read(ref stops) != before;
                if (isStopped) nina.Sequence.CancelAdvancedSequence();
            });
            if (run == null || isStopped) return StartCanceled;
            while (root.Status == SequenceEntityStatus.CREATED)
            {
                // NINA's task ends with the sequence, without an error in any case
                if (run.IsCompleted)
                {
                    return Volatile.Read(ref stops) != before
                        ? StartCanceled
                        : CommandResult.Failed(500, $"{Topic}.startFailed", watch.OwnReason ?? "NINA did not start the sequence");
                }
                await Task.Delay(LookInterval).ConfigureAwait(false);
            }
            return Devices.Done;
        });
    }

    /// <summary>NINA is told at once; the job ends when nothing of the sequence runs any more.</summary>
    public CommandResult Stop()
    {
        if (Root == null) return NotReady;
        Interlocked.Increment(ref stops);
        Task sending = Task.Run(() => SequenceController.OnUiThread(nina.Sequence.CancelAdvancedSequence));
        return jobs.Start(new JobPlan(StopJob, [StopJob], async job =>
        {
            await sending.ConfigureAwait(false);
            while (IsRunning || jobs.IsAtWork(StartCommand)) await Task.Delay(LookInterval, job.Token).ConfigureAwait(false);
            return null;
        }) { Timeout = StopTimeout, Replaces = [StopJob], CanCancel = false });
    }

    /// <param name="toEnd">Goes to the end area; otherwise to what comes after the running items.</param>
    public Task<CommandResult> SkipAsync(bool toEnd) => calls.RunAsync(Topic, () =>
    {
        if (Root is not { } root) return NotReady;
        if (!IsRunning) return NotRunning;
        SequenceController.OnUiThread(() =>
        {
            if (toEnd) EndButton().Execute(null);
            else root.SkipCurrentRunningItems();
        });
        return Devices.Done;
    });

    /// <summary>NINA's own button, which is not in its interface.</summary>
    private ICommand EndButton()
    {
        object sequencer = SequenceController.GetSequence2VM();
        return sequencer?.GetType().GetProperty("SkipToEndOfSequenceCommand")?.GetValue(sequencer) as ICommand
            ?? throw new InvalidOperationException("This version of NINA has no way to skip to the end");
    }

    /// <summary>The progress of all items. Not with NINA's own button, which asks in a message box.</summary>
    public Task<CommandResult> ResetAsync() => Alone($"{Topic}.reset", DriverCalls.Limit, root =>
    {
        SequenceController.RunEdit(root.ResetAll);
        return Task.FromResult(Devices.Done);
    });

    public AvailableSequences Available()
    {
        string folder = SequenceController.GetSequenceFolder();
        var found = new List<string>();
        if (Directory.Exists(folder)) AddSequences(folder, folder, found);
        return new AvailableSequences(found);
    }

    /// <remarks>What counts as a sequence follows the ninaAPI by Christian Palm.</remarks>
    private static void AddSequences(string root, string folder, List<string> found)
    {
        try
        {
            foreach (string file in Directory.GetFiles(folder, "*.json").Where(IsSequence))
            {
                found.Add(Path.GetRelativePath(root, file).Replace('\\', '/')[..^".json".Length]);
            }
            // A link to a folder above would never end
            foreach (string child in Directory.GetDirectories(folder).Where(child => new DirectoryInfo(child).LinkTarget == null)) AddSequences(root, child, found);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Logger.Warning($"v3: the list of sequences leaves out {folder}: {ex.Message}");
        }
    }

    private static bool IsSequence(string file)
    {
        try
        {
            using var reader = new StreamReader(file);
            var head = new char[HeadLength];
            return new string(head, 0, reader.ReadBlock(head, 0, HeadLength)).Contains(SequenceType);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <param name="name">One of <see cref="Available"/>, or a template or target of the same folder.</param>
    public Task<CommandResult> LoadFileAsync(string name)
    {
        string folder = SequenceController.GetSequenceFolder();
        string file = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(folder)) file = Path.GetFullPath(Path.Combine(folder, name + ".json"));
        }
        catch (ArgumentException)
        {
            // Not a name of a file at all
        }
        // Nobody reads other files of this computer
        if (file == null || !SequenceController.IsInsideFolder(file, folder) || !File.Exists(file))
        {
            return Task.FromResult(CommandResult.Failed(404, $"{Topic}.notFound", $"There is no sequence \"{name}\" in the folder of the profile"));
        }
        return Load(() => File.ReadAllText(file), file);
    }

    /// <param name="json">As NINA stores it in a file.</param>
    public Task<CommandResult> LoadContentAsync(string json) => Load(() => json, null);

    private Task<CommandResult> Load(Func<string> read, string file) => Alone($"{Topic}.load", StartLimit, _ =>
    {
        string json = read();
        bool loaded = false, isRunning = false;
        try
        {
            SequenceController.RunEdit(() =>
            {
                // Somebody may have started it in NINA while the file was read
                isRunning = IsRunning;
                if (!isRunning) loaded = SequenceController.SwitchTo(nina.Sequence, SequenceController.GetFactory(), json, file, refusesUnknown: true);
            });
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidCastException)
        {
            return Task.FromResult(NotLoaded(ex.Message));
        }
        if (isRunning) return Task.FromResult(Running);
        return Task.FromResult(loaded ? Devices.Done : NotLoaded("NINA does not know this as a sequence, a target or a template"));
    });

    private static CommandResult NotLoaded(string reason) => CommandResult.Failed(422, $"{Topic}.notLoaded", reason);

    /// <summary>Also of a running sequence, as over the ninaAPI: what has not begun yet uses the new target.</summary>
    /// <param name="index">In the order of the sequence, from 0.</param>
    /// <param name="position">J2000.</param>
    public Task<CommandResult> SetTargetAsync(int index, string name, Coordinates position, double positionAngle) => calls.RunAsync(Topic, () =>
    {
        if (Root == null) return NotReady;
        CommandResult result = Devices.Done;
        SequenceController.RunEdit(() =>
        {
            if (nina.Sequence.GetAllTargetsInAdvancedSequence().ElementAtOrDefault(index) is not { Target: { } target } container)
            {
                result = CommandResult.Failed(409, $"{Topic}.noSuchTarget", $"The sequence has no target {index}");
                return;
            }
            target.InputCoordinates.Coordinates = position;
            target.TargetName = name;
            target.PositionAngle = positionAngle;
            container.Name = name;
            // On PINS the items below do not hear of the new coordinates otherwise
            container.AfterParentChanged();
        });
        return result;
    });

    /// <summary>One at a time, and not while the sequence runs.</summary>
    private Task<CommandResult> Alone(string command, TimeSpan limit, Func<ISequenceRootContainer, Task<CommandResult>> work) =>
        calls.RunAsync(Topic, () => jobs.HoldAsync(command, Topic, async () =>
        {
            if (Root is not { } root) return NotReady;
            return IsRunning ? Running : await work(root).ConfigureAwait(false);
        }), limit: limit);

    /// <summary>The areas for start, targets and end are always there.</summary>
    private static bool IsEmpty(ISequenceRootContainer root) =>
        HasNoLogic(root) && root.GetItemsSnapshot().All(item => item is ISequenceContainer area && HasNoLogic(area) && area.GetItemsSnapshot().Count == 0);

    private static bool HasNoLogic(ISequenceContainer container) =>
        container is not SequenceContainer own || (own.GetTriggersSnapshot().Count == 0 && own.GetConditionsSnapshot().Count == 0);

    /// <summary>As NINA does before it validates. It has to have read its templates.</summary>
    private static async Task FillLinkedTemplates(ISequenceContainer root)
    {
        for (long began = Environment.TickCount64; ; await Task.Delay(LookInterval).ConfigureAwait(false))
        {
            bool isLoading = false;
            SequenceController.RunEdit(() => isLoading = SequenceController.ResolveLinkedTemplates(root, 0, fillsAll: true));
            if (!isLoading || Environment.TickCount64 - began > TemplatesWithin.TotalMilliseconds) return;
        }
    }

    /// <summary>What NINA would show before the start, by its rules.</summary>
    private static IReadOnlyList<string> Issues(ISequenceContainer root)
    {
        var issues = new List<string>();
        Collect(root);
        return issues.Distinct().ToArray();

        void Collect(ISequenceContainer container)
        {
            if (container is IConditionable conditions) foreach (ISequenceCondition condition in conditions.GetConditionsSnapshot()) Validate(condition);
            if (container is ITriggerable triggers) foreach (ISequenceTrigger trigger in triggers.GetTriggersSnapshot()) Validate(trigger);
            foreach (ISequenceItem item in container.GetItemsSnapshot())
            {
                Validate(item);
                // An immutable one has checked its content itself
                if (item is ISequenceContainer child and not IImmutableContainer && item.Status != SequenceEntityStatus.DISABLED) Collect(child);
            }
        }

        void Validate(ISequenceEntity entity)
        {
            if (entity.Status == SequenceEntityStatus.DISABLED || entity is not IValidatable checkable) return;
            checkable.Validate();
            if (checkable.Issues != null) issues.AddRange(checkable.Issues);
        }
    }
}
