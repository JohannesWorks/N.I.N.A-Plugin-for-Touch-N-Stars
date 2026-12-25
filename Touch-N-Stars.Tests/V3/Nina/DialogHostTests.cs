using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NINA.Core.MyMessageBox;
using NINA.Core.Utility.WindowService;
using TouchNStars.Server.V3.Domains;
using TouchNStars.Server.V3.Platform;
using Xunit;

namespace TouchNStars.Tests.V3.Nina;

/// <summary>
/// Real WPF windows with a user interface thread of their own. They are laid out but never shown, so the tests run
/// without a desktop; the templates of NINA are not there.
/// </summary>
public sealed class DialogHostTests : IDisposable
{
    private readonly Dispatcher ui;
    private readonly Thread thread;
    private readonly List<Window> windows = new();
    private readonly List<string> log = new();
    private readonly List<string> pressed = new();
    private readonly DialogHost host;

    public DialogHostTests()
    {
        var started = new TaskCompletionSource<Dispatcher>();
        thread = new Thread(() =>
        {
            started.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ui = started.Task.Result;
        host = new DialogHost(ui, () => windows, log.Add);
    }

    public void Dispose()
    {
        ui.InvokeShutdown();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        Assert.Empty(log);
    }

    private void Open(Func<Window> create) => ui.Invoke(() =>
    {
        Window window = create();
        window.ApplyTemplate();
        // The window itself is collapsed as long as it is not shown
        ((UIElement)VisualTreeHelper.GetChild(window, 0)).Measure(new Size(1000, 1000));
        windows.Add(window);
    });

    private Button Button(string text, bool isDefault = false, bool isCancel = false, bool enabled = true) => With(
        new Button { Content = new TextBlock { Text = text }, IsDefault = isDefault, IsCancel = isCancel, IsEnabled = enabled },
        button => button.Click += (_, _) =>
        {
            Thread.Sleep(100); // whoever does not wait for the handler sees nothing pressed
            pressed.Add(text);
        });

    private static T With<T>(T item, Action<T> change)
    {
        change(item);
        return item;
    }

    private static StackPanel Stack(params UIElement[] children) => With(new StackPanel(), panel =>
    {
        foreach (UIElement child in children) panel.Children.Add(child);
    });

    /// <summary>As NINA's window service does it; the template stands for the one NINA has for this view model.</summary>
    private CustomWindow Dialog(string title, object model, Func<UIElement>? template = null) => new()
    {
        Title = title,
        Content = model,
        CloseCommand = new DialogModels.Command(() => pressed.Add($"X of {title}")),
        ContentTemplateSelector = new Selector(template)
    };

    private sealed class Selector(Func<UIElement>? create) : DataTemplateSelector
    {
        private static readonly DependencyProperty Create =
            DependencyProperty.RegisterAttached("Create", typeof(Func<UIElement>), typeof(Selector), new PropertyMetadata((d, e) =>
                ((ContentControl)d).Content = ((Func<UIElement>)e.NewValue)()));

        public override DataTemplate SelectTemplate(object item, DependencyObject container)
        {
            var root = new FrameworkElementFactory(typeof(ContentControl));
            if (create != null) root.SetValue(Create, create);
            return new DataTemplate { VisualTree = root };
        }
    }

    private Window MessageBox() => new()
    {
        Title = "Meridian Flip",
        DataContext = new MyMessageBox { Title = "Meridian Flip", Text = "Continue the sequence?" },
        Content = Stack(
            new TextBlock { Text = "Continue the sequence?" },
            With(Button("Cancel", isCancel: true), b => b.Visibility = Visibility.Hidden),
            With(Button("OK", isDefault: true), b => b.Visibility = Visibility.Hidden),
            Button("Yes", isDefault: true),
            Button("No", isCancel: true))
    };

    [Fact]
    public async Task They_match_the_fixture()
    {
        object solving = DialogModels.PlateSolving(), flip = DialogModels.MeridianFlip();
        Open(() => Dialog("Slew and center", solving));
        Open(() => Dialog("Automated Meridian Flip", flip, () => Button("Cancel", isCancel: true)));
        Open(() => Dialog("Rotation required", DialogModels.Rotator(), () => new TextBlock { Text = "Turn it" }));
        Open(MessageBox);
        await DialogModels.AssertMatchFixture(new Renumbered(await host.ReadAsync()));
    }

    /// <summary>The ids of the buttons count through all windows; the fixture shows them from 1 in each.</summary>
    private sealed class Renumbered(IReadOnlyList<OpenDialog> dialogs) : IDialogHost
    {
        public Task<IReadOnlyList<OpenDialog>> ReadAsync() => Task.FromResult<IReadOnlyList<OpenDialog>>(dialogs.Select(d =>
            d with { Buttons = d.Buttons.Select((b, i) => b with { Id = $"{i + 1}" }).ToArray() }).ToArray());

        public Task<DialogOutcome> AnswerAsync(string dialogId, string buttonId) => throw new NotSupportedException();
        public Task<DialogOutcome> CloseAsync(string dialogId) => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_ids_stay_the_same_and_are_never_used_again()
    {
        Open(MessageBox);
        OpenDialog first = Assert.Single(await host.ReadAsync());
        OpenDialog again = Assert.Single(await host.ReadAsync());
        Assert.Equal(first.Id, again.Id);
        Assert.Equal(first.Buttons, again.Buttons);
        ui.Invoke(windows.Clear);
        Open(MessageBox);
        OpenDialog second = Assert.Single(await host.ReadAsync());
        Assert.NotEqual(first.Id, second.Id);
        Assert.Empty(first.Buttons.Select(b => b.Id).Intersect(second.Buttons.Select(b => b.Id)));

        Assert.Equal(DialogOutcome.NotOpen, await host.AnswerAsync(first.Id, first.Buttons[0].Id));
        Assert.Equal(DialogOutcome.NoSuchButton, await host.AnswerAsync(second.Id, first.Buttons[0].Id));
        Assert.Empty(pressed);
    }

    [Fact]
    public async Task The_named_button_is_pressed_and_has_been_handled_when_the_answer_comes()
    {
        Open(MessageBox);
        Open(MessageBox);
        IReadOnlyList<OpenDialog> dialogs = await host.ReadAsync();
        Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(dialogs[0].Id, dialogs[0].Buttons.Single(b => b.Text == "No").Id));
        Assert.Equal(["No"], pressed);
    }

    [Fact]
    public async Task A_button_that_became_disabled_is_neither_offered_nor_pressed()
    {
        Button button = null!;
        Open(() => new Window { Content = button = Button("Yes") });
        OpenDialog dialog = Assert.Single(await host.ReadAsync());
        ui.Invoke(() => button.IsEnabled = false);
        Assert.Equal(DialogOutcome.NoSuchButton, await host.AnswerAsync(dialog.Id, dialog.Buttons[0].Id));
        Assert.Empty(pressed);
        Assert.Empty(Assert.Single(await host.ReadAsync()).Buttons);
    }

    [Fact]
    public async Task Close_runs_the_close_command_of_the_named_window()
    {
        Open(() => Dialog("One", new object()));
        Open(() => Dialog("Two", new object()));
        Open(MessageBox);
        IReadOnlyList<OpenDialog> dialogs = await host.ReadAsync();
        Assert.Equal([true, true, false], dialogs.Select(d => d.CanClose));
        Assert.Equal(DialogOutcome.Done, await host.CloseAsync(dialogs[0].Id));
        Assert.Equal(DialogOutcome.CannotClose, await host.CloseAsync(dialogs[2].Id));
        Assert.Equal(DialogOutcome.NotOpen, await host.CloseAsync("99"));
        Assert.Equal(["X of One"], pressed);
    }

    [Fact]
    public async Task Only_what_a_user_can_press_and_name_is_a_button()
    {
        Open(() => new Window
        {
            Content = Stack(
                Button("Yes"),
                Button("Disabled", enabled: false),
                Button("PART", enabled: true).Named("PART_Something"),
                new Button { Content = new Border() },
                new Button { Content = new Border(), ToolTip = "Reload" },
                new Button { Content = "Plain" },
                With(Stack(Button("In a hidden panel")), panel => panel.Visibility = Visibility.Collapsed),
                With(Button("Title bar"), b => System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(b, true)))
        });
        Assert.Equal(["Yes", "Reload", "Plain"], Assert.Single(await host.ReadAsync()).Buttons.Select(b => b.Text));
    }

    [Fact]
    public async Task An_unknown_dialog_shows_the_texts_of_its_window_unless_there_are_too_many()
    {
        Open(() => new Window
        {
            Title = "Title",
            Content = Stack(new TextBlock { Text = "Title" }, new TextBlock { Text = "Swap the filter" }, new TextBlock { Text = "Then go on" }, Button("OK"))
        });
        Open(() => new Window { Content = Stack(Enumerable.Range(1, 21).Select(i => (UIElement)new TextBlock { Text = $"{i}" }).ToArray()) });
        Assert.Equal(["Swap the filter\nThen go on", null], (await host.ReadAsync()).Select(d => d.Text));
    }

    [Fact]
    public async Task A_user_interface_that_hangs_gets_no_click_later()
    {
        Open(MessageBox);
        OpenDialog dialog = Assert.Single(await host.ReadAsync());
        using var hang = new ManualResetEventSlim();
        _ = ui.InvokeAsync(() => hang.Wait(TimeSpan.FromSeconds(20)));
        Task<IReadOnlyList<OpenDialog>> read = host.ReadAsync();
        Assert.Equal(DialogOutcome.NotResponding, await host.AnswerAsync(dialog.Id, dialog.Buttons[0].Id));
        Assert.False(read.IsCompleted);
        hang.Set();
        await read;
        Assert.Empty(pressed);
        Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(dialog.Id, dialog.Buttons[0].Id));
        Assert.Equal(["Yes"], pressed);
    }

    [Fact]
    public async Task Without_a_user_interface_there_are_no_dialogs()
    {
        IDialogHost none = V3Platform.CreateDialogHost(log.Add);
        Assert.Empty(await none.ReadAsync());
        Assert.Equal(DialogOutcome.NotOpen, await none.AnswerAsync("1", "1"));
        Assert.Equal(DialogOutcome.NotOpen, await none.CloseAsync("1"));
    }
}

file static class Naming
{
    public static Button Named(this Button button, string name)
    {
        button.Name = name;
        return button;
    }
}
