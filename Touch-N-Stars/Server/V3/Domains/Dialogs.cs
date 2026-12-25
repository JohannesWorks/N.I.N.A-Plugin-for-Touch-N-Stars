using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>An open dialog or message box.</summary>
internal sealed record OpenDialog(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("buttons")] IReadOnlyList<DialogButton> Buttons,
    [property: JsonPropertyName("canClose")] bool CanClose)
{
    [JsonPropertyName("plateSolving")] public PlateSolvingDetails PlateSolving { get; init; }
    [JsonPropertyName("meridianFlip")] public MeridianFlipDetails MeridianFlip { get; init; }
    [JsonPropertyName("manualRotator")] public ManualRotatorDetails ManualRotator { get; init; }
}

internal sealed record DialogButton(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("isDefault")] bool IsDefault,
    [property: JsonPropertyName("isCancel")] bool IsCancel);

/// <summary>What became of pressing a button.</summary>
internal enum DialogOutcome
{
    Done,
    NotOpen,
    NoSuchButton,
    CannotClose,
    NotResponding
}

/// <summary>
/// The dialogs of the application, which differ completely between NINA and PINS. The ids are unique as long as the
/// application runs. Nothing here may block the caller for long.
/// </summary>
internal interface IDialogHost
{
    /// <summary>All open dialogs, the oldest first.</summary>
    Task<IReadOnlyList<OpenDialog>> ReadAsync();

    /// <summary>Presses this button of this dialog, or nothing at all.</summary>
    Task<DialogOutcome> AnswerAsync(string dialogId, string buttonId);

    /// <summary>The close button in the title bar.</summary>
    Task<DialogOutcome> CloseAsync(string dialogId);
}

/// <summary>The topic <c>dialogs</c> and its commands.</summary>
internal sealed class Dialogs(IDialogHost host, string session)
{
    // The hosts count from 1 again after a restart. With the session in front, an answer that was meant for a dialog
    // of yesterday does not press a button of today's.
    private readonly string prefix = session + "-";
    private readonly HashSet<string> beingAnswered = new();

    public async Task<object> ReadAsync() =>
        (await host.ReadAsync().ConfigureAwait(false)).Select(dialog => dialog with { Id = prefix + dialog.Id }).ToArray();

    public Task<CommandResult> AnswerAsync(string dialogId, string buttonId) =>
        PressAsync(dialogId, buttonId, id => host.AnswerAsync(id, buttonId));

    public Task<CommandResult> CloseAsync(string dialogId) => PressAsync(dialogId, null, host.CloseAsync);

    private async Task<CommandResult> PressAsync(string dialogId, string buttonId, Func<string, Task<DialogOutcome>> press)
    {
        if (!dialogId.StartsWith(prefix, StringComparison.Ordinal)) return NotOpen();

        // Two clients may answer at the same moment, and neither NINA nor PINS makes sure that only one gets through.
        lock (beingAnswered)
        {
            if (!beingAnswered.Add(dialogId))
            {
                return CommandResult.Failed(409, "dialogs.beingAnswered", "Another command is pressing a button of this dialog right now");
            }
        }

        try
        {
            return await press(dialogId[prefix.Length..]).ConfigureAwait(false) switch
            {
                DialogOutcome.Done => new CommandResult(200, new { }),
                DialogOutcome.NoSuchButton => CommandResult.Failed(409, "dialogs.noSuchButton", $"This dialog has no button \"{buttonId}\" that can be pressed"),
                DialogOutcome.CannotClose => CommandResult.Failed(409, "dialogs.cannotClose", "This dialog has to be answered"),
                DialogOutcome.NotResponding => CommandResult.Failed(500, "dialogs.notResponding", "NINA's user interface does not react; nothing was pressed"),
                _ => NotOpen()
            };
        }
        finally
        {
            lock (beingAnswered) beingAnswered.Remove(dialogId);
        }
    }

    private static CommandResult NotOpen() => CommandResult.Failed(404, "dialogs.notOpen", "This dialog is not open");
}
