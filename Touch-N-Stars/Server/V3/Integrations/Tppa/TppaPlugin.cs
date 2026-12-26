using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NINA.Plugin.Interfaces;

namespace TouchNStars.Server.V3.Integrations.Tppa;

/// <summary>What TPPA's window in NINA is doing.</summary>
/// <param name="Status">Of its last run, a <c>SequenceEntityStatus</c> of NINA. A run that was stopped is CREATED again.</param>
/// <param name="Issues">Why its last start was refused.</param>
/// <param name="ManualMode">What it was told last, like the next one.</param>
/// <param name="Instruction">Whether the instruction of a sequence is at work, and whether it was asked to pause; null if none is.</param>
internal sealed record TppaRun(
    bool IsRunning, bool IsPausing, string Status, IReadOnlyList<string> Issues, bool ManualMode, bool StartFromCurrentPosition, InstructionRun Instruction);

internal sealed record InstructionRun(bool IsPausing);

/// <summary>
/// Three Point Polar Alignment by Stefan Berg, seen in 2.2.7.0 (NINA) and 2.2.8.0 (the fork for PINS).
/// <para>
/// Commands are messages of NINA's broker, all version 1: <c>PolarAlignmentPlugin_DockablePolarAlignmentVM_StartAlignment</c>
/// and <c>…_StopAlignment</c> for the window, <c>PolarAlignmentPlugin_PolarAlignment_PauseAlignment</c> and
/// <c>…_ResumeAlignment</c> for the window and the instruction of a sequence. Both send
/// <c>PolarAlignmentPlugin_PolarAlignment_AlignmentError</c> and <c>…_Progress</c>, see <see cref="TppaSource"/>.
/// </para>
/// <para>
/// No message tells of the start or the end of an alignment, nor why NINA refuses one. The view model of the window has it
/// in public members (<c>ExecuteCommand.IsRunning</c>, <c>PolarAlignment.Status</c>, <c>Issues</c>, <c>IsPausing</c>), but
/// the only way there is the private list <c>subscribers</c> of NINA's broker. It is only read: nothing that moves the
/// mount goes this way.
/// </para>
/// </summary>
internal sealed class TppaPlugin(IMessageBroker broker, Func<string, ForeignAssembly> find = null)
    : ForeignPlugin("tppa", "NINA.Plugins.PolarAlignment", new Version(2, 2, 8, 0), find)
{
    public const string AlignmentErrorMessage = "PolarAlignmentPlugin_PolarAlignment_AlignmentError";
    public const string ProgressMessage = "PolarAlignmentPlugin_PolarAlignment_Progress";

    private const string StartMessage = "PolarAlignmentPlugin_DockablePolarAlignmentVM_StartAlignment";
    private const string StopMessage = "PolarAlignmentPlugin_DockablePolarAlignmentVM_StopAlignment";
    private const string PauseMessage = "PolarAlignmentPlugin_PolarAlignment_PauseAlignment";
    private const string ResumeMessage = "PolarAlignmentPlugin_PolarAlignment_ResumeAlignment";

    /// <summary>
    /// Never while one runs: TPPA would forget how to stop the first one, and release the camera while both use it.
    /// </summary>
    public Task SendStart(TppaSettings settings) => PluginMessage.Send(broker, StartMessage, settings);

    /// <summary>Does nothing if none runs, also when it is sent twice. Does not reach the instruction of a sequence.</summary>
    /// <param name="isStuck">
    /// A first stop was in vain. While TPPA waits for the user to turn the mount by hand it looks at nothing but the pause,
    /// and only there it finds that it was stopped. Left alone it would wait for ever and switch the tracking off at the
    /// end of any later slew.
    /// </param>
    public async Task SendStop(bool isStuck = false)
    {
        await PluginMessage.Send(broker, StopMessage).ConfigureAwait(false);
        // Never without its window at work: a pause also reaches the instruction of a sequence
        if (isStuck && IsRunning()) await PluginMessage.Send(broker, PauseMessage).ConfigureAwait(false);
    }

    public Task SendPause() => PluginMessage.Send(broker, PauseMessage);

    public Task SendResume() => PluginMessage.Send(broker, ResumeMessage);

    protected override void Check(Assembly assembly) => ReadRun();

    public TppaRun ReadRun()
    {
        object window = FindWindow() ?? throw new InvalidOperationException("Its window does not listen to messages");
        object alignment = Foreign.Get(window, "PolarAlignment");
        return new TppaRun(
            Foreign.Get<bool>(Foreign.Get(window, "ExecuteCommand"), "IsRunning"),
            Foreign.Get<bool>(alignment, "IsPausing"),
            Foreign.Get(alignment, "Status")?.ToString(),
            (Foreign.Get(alignment, "Issues") as IEnumerable<string>)?.ToArray() ?? [],
            Foreign.Get<bool>(alignment, "ManualMode"),
            Foreign.Get<bool>(alignment, "StartFromCurrentPosition"),
            FindInstruction(alignment));
    }

    /// <summary>Every instruction there is listens for the pause, those of templates and the one of the window included.</summary>
    private InstructionRun FindInstruction(object ofWindow)
    {
        object running = Subscribers(PauseMessage).FirstOrDefault(subscriber =>
            subscriber.GetType().Name == "PolarAlignment" && !ReferenceEquals(subscriber, ofWindow) && Foreign.Get(subscriber, "Status")?.ToString() == "RUNNING");
        return running == null ? null : new InstructionRun(Foreign.Get<bool>(running, "IsPausing"));
    }

    /// <summary>For the shutdown at the end of the night: false also if it cannot be known.</summary>
    public bool IsRunning()
    {
        try
        {
            return FindWindow() != null && ReadRun().IsRunning;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private object FindWindow() => Subscribers(StartMessage).FirstOrDefault(subscriber => subscriber.GetType().Name == "DockablePolarAlignmentVM");

    private object[] Subscribers(string message)
    {
        var subscribers = broker?.GetType().GetField("subscribers", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(broker) as IDictionary;
        return (subscribers?[message] as IEnumerable)?.Cast<object>().ToArray() ?? [];
    }
}
