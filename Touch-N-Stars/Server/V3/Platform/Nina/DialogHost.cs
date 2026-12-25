using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using NINA.Core.Utility.Notification;
using NINA.Core.Utility.WindowService;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3.Platform;

/// <summary>
/// The dialogs of NINA are windows, so their content is only known to the thread of the user interface. All work there
/// is queued and awaited; no thread of the plugin blocks on it.
/// </summary>
internal sealed class DialogHost(Dispatcher dispatcher, Func<IEnumerable<Window>> openWindows, Action<string> logWarning) : IDialogHost
{
    /// <summary>How long the user interface may take to press a button, before it is taken back.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    // A window with more is no question to the user, but a tool with tables or charts
    public const int MaximumTexts = 20;
    public const int MaximumButtons = 20;

    // Looking at a window costs time of the user interface, twice a second
    public const int MaximumElements = 5000;

    // What the mouse, the keyboard and screen readers end up in. The public ways either only queue the click, and the
    // dialog may be closed by the time it runs, or leave out the command or the closing by a cancel button.
    private static readonly Action<ButtonBase> Click =
        typeof(ButtonBase).GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance).CreateDelegate<Action<ButtonBase>>();

    private readonly DialogContent content = new(logWarning);
    private readonly Ids windowIds = new();
    private readonly Ids buttonIds = new();

    /// <summary>Everything that opened on top of NINA. Only for the thread of the user interface.</summary>
    public static bool IsDialog(Window window, Window mainWindow) =>
        window.IsVisible
        && window != mainWindow
        && window is not NotificationHostWindow
        // A panel of the imaging tab that was dragged out of the main window
        && window.GetType().Namespace?.StartsWith("AvalonDock", StringComparison.Ordinal) != true;

    public async Task<IReadOnlyList<OpenDialog>> ReadAsync() => dispatcher == null
        ? []
        : await dispatcher.InvokeAsync(() => openWindows().Select(Describe).ToArray(), DispatcherPriority.Background);

    public Task<DialogOutcome> AnswerAsync(string dialogId, string buttonId) => PressAsync(dialogId, window =>
        Look(window).Buttons.Find(button => buttonIds.Of(button) == buttonId) is { } button
            ? (DialogOutcome.Done, () => Click(button))
            : (DialogOutcome.NoSuchButton, null));

    public Task<DialogOutcome> CloseAsync(string dialogId) => PressAsync(dialogId, window =>
        CanClose(window) ? (DialogOutcome.Done, () => ((CustomWindow)window).CloseCommand.Execute(null)) : (DialogOutcome.CannotClose, null));

    /// <summary>
    /// Finds and presses in one go, so that nobody can close the dialog in between. What the button runs must not throw
    /// into the user interface either: NINA then asks whether to shut down. The task of an operation keeps it.
    /// </summary>
    private async Task<DialogOutcome> PressAsync(string dialogId, Func<Window, (DialogOutcome, Action)> find)
    {
        if (dispatcher == null) return DialogOutcome.NotOpen;

        var begun = new TaskCompletionSource<DialogOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        DispatcherOperation operation = dispatcher.InvokeAsync(() =>
        {
            (DialogOutcome outcome, Action press) = openWindows().FirstOrDefault(window => windowIds.Of(window) == dialogId) is { } window
                ? find(window)
                : (DialogOutcome.NotOpen, null);
            begun.SetResult(outcome);
            press?.Invoke();
        });
        await Task.WhenAny(begun.Task, operation.Task, Task.Delay(Patience)).ConfigureAwait(false);
        // Succeeds only as long as it has not begun, so the button is pressed either in time or never
        if (operation.Abort() || operation.Status == DispatcherOperationStatus.Aborted) return DialogOutcome.NotResponding;

        // Until the click has been handled: another client would otherwise still find the dialog open. A click that opens
        // another dialog is not over before that one is closed, but the user interface goes on in the meantime.
        await Task.WhenAny(dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background).Task, Task.Delay(Patience)).ConfigureAwait(false);
        if (operation.Task.IsCompleted)
        {
            await operation.Task.ConfigureAwait(false);
        }
        else
        {
            _ = operation.Task.ContinueWith(late => logWarning($"v3: a button failed after its dialog had been answered: {late.Exception}"),
                TaskContinuationOptions.OnlyOnFaulted);
        }
        return await begun.Task.ConfigureAwait(false);
    }

    private OpenDialog Describe(Window window)
    {
        // The window service puts the view model into the content, message boxes have it as their data context
        object model = window.Content is null or string or UIElement ? window.DataContext ?? window : window.Content;
        (List<Button> buttons, string text) = Look(window);
        OpenDialog dialog = content.Describe(
            new OpenDialog(windowIds.Of(window), model.GetType().FullName, window.Title, null,
                buttons.Select(button => new DialogButton(buttonIds.Of(button), TextOf(button), button.IsDefault, button.IsCancel)).ToArray(),
                CanClose(window)),
            model);
        return dialog.Text == null && dialog.PlateSolving == null && dialog.MeridianFlip == null && dialog.ManualRotator == null
            ? dialog with { Text = text }
            : dialog;
    }

    private static bool CanClose(Window window)
    {
        try
        {
            return window is CustomWindow { CloseCommand: { } close } && !IsBlocked(window) && close.CanExecute(null);
        }
        catch (Exception)
        {
            // As good as no; it must not cost the other dialogs
            return false;
        }
    }

    /// <summary>A modal dialog switches the other windows off for mouse and keyboard, which only Windows knows about.</summary>
    private static bool IsBlocked(Window window) =>
        new WindowInteropHelper(window).Handle is var handle && handle != IntPtr.Zero && !IsWindowEnabled(handle);

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr window);

    /// <summary>The buttons a user can press, and all other texts, unless there are too many.</summary>
    private static (List<Button> Buttons, string Text) Look(Window window)
    {
        var buttons = new List<Button>();
        var texts = new List<string>();
        bool blocked = IsBlocked(window);
        foreach (DependencyObject item in Visible(window).Take(MaximumElements))
        {
            if (item is Button button)
            {
                if (!blocked && buttons.Count < MaximumButtons && IsOffered(button)) buttons.Add(button);
            }
            else if (item is TextBlock { Text: var text } && texts.Count <= MaximumTexts
                && !string.IsNullOrWhiteSpace(text) && text != window.Title && !texts.Contains(text))
            {
                texts.Add(text);
            }
            if ((blocked || buttons.Count == MaximumButtons) && texts.Count > MaximumTexts) break;
        }
        return (buttons, texts.Count is 0 or > MaximumTexts ? null : string.Join("\n", texts));
    }

    /// <summary>
    /// Not those in the title bar and not those that belong to a control, such as a drop-down list. What has no text at
    /// all cannot be offered.
    /// </summary>
    private static bool IsOffered(Button button) =>
        button.IsEnabled
        && !WindowChrome.GetIsHitTestVisibleInChrome(button)
        && !button.Name.StartsWith("PART_", StringComparison.Ordinal)
        && TextOf(button) != null;

    private static string TextOf(Button button) =>
        ((string[])[.. Visible(button).OfType<TextBlock>().Select(block => block.Text), button.Content as string, button.ToolTip as string])
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));

    /// <summary>What is shown below this element, in the order of the window. A button counts as one thing.</summary>
    private static IEnumerable<DependencyObject> Visible(DependencyObject root)
    {
        var open = new Stack<DependencyObject>();
        for (DependencyObject item = root; item != null; item = open.Count > 0 ? open.Pop() : null)
        {
            if (item != root)
            {
                if (item is UIElement { Visibility: not Visibility.Visible }) continue;
                yield return item;
                if (item is Button) continue;
            }
            for (int i = VisualTreeHelper.GetChildrenCount(item) - 1; i >= 0; i--) open.Push(VisualTreeHelper.GetChild(item, i));
        }
    }

    /// <summary>Numbers for objects, for as long as they live. Only for the thread of the user interface.</summary>
    private sealed class Ids
    {
        private readonly ConditionalWeakTable<object, string> known = new();
        private int last;

        public string Of(object item) => known.GetValue(item, _ => (++last).ToString(CultureInfo.InvariantCulture));
    }
}
