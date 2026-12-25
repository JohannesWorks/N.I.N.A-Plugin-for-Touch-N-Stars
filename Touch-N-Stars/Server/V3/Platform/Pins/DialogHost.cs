using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using NINA.Core.Model;
using NINA.Core.MyMessageBox;
using NINA.Core.SignalR;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3.Platform;

/// <summary>
/// The dialogs of PINS, which has no windows: a list of view models with buttons, and message boxes that wait for the
/// answer of a client.
/// </summary>
internal sealed class DialogHost(Action<string> logWarning) : IDialogHost
{
    private static readonly string MessageBoxType = typeof(MyMessageBox).FullName;

    private readonly DialogContent content = new(logWarning);

    // PINS takes an answered message box out of its list only when the code that showed it goes on
    private readonly object gate = new();
    private readonly HashSet<string> answered = new();

    public Task<IReadOnlyList<OpenDialog>> ReadAsync() => Task.FromResult<IReadOnlyList<OpenDialog>>(
        DialogService.GetAllDialogs().Select(dialog => (dialog.CreatedAt.ToUniversalTime(), Describe(dialog)))
            .Concat(OpenMessageBoxes().Select(box => (box.Timestamp.ToUniversalTime(), Describe(box))))
            .OrderBy(dialog => dialog.Item1)
            .Select(dialog => dialog.Item2)
            .ToArray());

    public async Task<DialogOutcome> AnswerAsync(string dialogId, string buttonId)
    {
        if (OpenMessageBoxes().FirstOrDefault(box => box.Id == dialogId) is { } messageBox)
        {
            if (Buttons(messageBox).All(button => button.Id != buttonId)) return DialogOutcome.NoSuchButton;
            await MyMessageBoxBroadcaster.Instance.HandleMessageBoxResponseAsync(dialogId, buttonId).ConfigureAwait(false);
            lock (gate) answered.Add(dialogId);
            return DialogOutcome.Done;
        }

        if (Find(dialogId) is not { } dialog) return DialogOutcome.NotOpen;
        if (Buttons(dialog).All(button => button.Id != buttonId)) return DialogOutcome.NoSuchButton;
        return DialogService.ClickButton(dialog.DialogId, buttonId) ? DialogOutcome.Done : DialogOutcome.NotOpen;
    }

    public Task<DialogOutcome> CloseAsync(string dialogId)
    {
        if (OpenMessageBoxes().Any(box => box.Id == dialogId)) return Task.FromResult(DialogOutcome.CannotClose);
        if (Find(dialogId) is not { } dialog) return Task.FromResult(DialogOutcome.NotOpen);
        if (!CanClose(dialog)) return Task.FromResult(DialogOutcome.CannotClose);

        // Not the hidden button PART_CloseButton: it closes whatever the window service of this dialog shows now
        return Task.FromResult(DialogService.CloseDialog(dialog.DialogId, false) ? DialogOutcome.Done : DialogOutcome.NotOpen);
    }

    private static DialogService.DialogInfo Find(string dialogId) =>
        DialogService.GetAllDialogs().FirstOrDefault(dialog => IdOf(dialog) == dialogId);

    private static string IdOf(DialogService.DialogInfo dialog) => dialog.DialogId.ToString(CultureInfo.InvariantCulture);

    private static string TypeOf(DialogService.DialogInfo dialog) => dialog.DataContext?.GetType().FullName ?? dialog.ContentType;

    private static bool CanClose(DialogService.DialogInfo dialog) => TypeOf(dialog) != MessageBoxType;

    private OpenDialog Describe(DialogService.DialogInfo dialog)
    {
        var open = new OpenDialog(IdOf(dialog), TypeOf(dialog), dialog.Title,
            // PINS writes the class instead of its text there
            string.IsNullOrWhiteSpace(dialog.Message) || dialog.Message == typeof(ApplicationStatus).FullName ? null : dialog.Message,
            Buttons(dialog), CanClose(dialog));
        return dialog.DataContext == null ? open : content.Describe(open, dialog.DataContext);
    }

    /// <summary>
    /// PINS presses the first button whose name or text matches, whatever the case. One that is hidden behind another
    /// is left out: naming it would press the wrong one.
    /// </summary>
    private static DialogButton[] Buttons(DialogService.DialogInfo dialog) => dialog.Buttons
        .Where(button => button.Name?.StartsWith("PART_", StringComparison.Ordinal) == false)
        .Where(button => button == dialog.Buttons.First(other => Same(other.Name, button.Name) || Same(other.Text, button.Name)))
        .Select(button => new DialogButton(button.Name, button.Text, button.IsDefault, button.IsCancel))
        .ToArray();

    private static bool Same(string one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    private List<MyMessageBoxMessage> OpenMessageBoxes()
    {
        lock (gate)
        {
            IList<MyMessageBoxMessage> active = MyMessageBoxBroadcaster.GetActiveMessageBoxes();
            answered.IntersectWith(active.Select(box => box.Id));
            return active.Where(box => !answered.Contains(box.Id)).ToList();
        }
    }

    private static OpenDialog Describe(MyMessageBoxMessage box) =>
        new(box.Id, MessageBoxType, box.Title ?? "", string.IsNullOrWhiteSpace(box.Text) ? null : box.Text, Buttons(box), false);

    private static DialogButton[] Buttons(MyMessageBoxMessage box)
    {
        string[] names = box.Button switch
        {
            nameof(MessageBoxButton.OKCancel) => ["OK", "Cancel"],
            nameof(MessageBoxButton.YesNo) => ["Yes", "No"],
            nameof(MessageBoxButton.YesNoCancel) => ["Yes", "No", "Cancel"],
            _ => ["OK"]
        };
        return names.Select(name => new DialogButton(name, name, name == box.DefaultResult,
            name == "Cancel" || (name == "No" && names.Length == 2))).ToArray();
    }
}
