using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using NINA.Core.Utility.Notification;
using NINA.Core.Utility.WindowService;
using TouchNStars.Server.V3.Domains;
using TouchNStars.Server.V3.Platform;
using Xunit;

namespace AvalonDock.Controls
{
    /// <summary>Stands for the window of a panel that was dragged out of NINA's main window.</summary>
    public sealed class LayoutAnchorableFloatingWindowControl : Window;
}

namespace TouchNStars.Tests.V3.Nina
{
    /// <summary>
    /// Windows that are really open, far outside of the screen: what Windows itself does with modal ones, and what
    /// happens when somebody else closes them, does not exist in windows that are only laid out.
    /// </summary>
    public sealed class ShownWindowTests : IDisposable
    {
        private readonly Dispatcher ui;
        private readonly Thread thread;
        private readonly List<Window> windows = new();
        private readonly Lock gate = new();
        private readonly List<string> events = new();
        private readonly List<string> log = new();
        private readonly List<Exception> unhandled = new();
        private readonly DialogHost host;
        private Window? main;

        public ShownWindowTests()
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
            // Where NINA asks whether to shut down
            ui.UnhandledException += (_, e) =>
            {
                unhandled.Add(e.Exception);
                e.Handled = true;
            };
            host = new DialogHost(ui, () => windows.Where(window => DialogHost.IsDialog(window, main!)), message => { lock (gate) log.Add(message); });
        }

        public void Dispose()
        {
            ui.InvokeShutdown();
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
            Assert.Empty(unhandled);
        }

        private void Happened(string what)
        {
            lock (gate) events.Add(what);
        }

        private string[] Events
        {
            get { lock (gate) return events.ToArray(); }
        }

        private T Outside<T>(T window) where T : Window
        {
            window.Width = window.Height = 200;
            window.Left = window.Top = -20000;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.ShowActivated = window.ShowInTaskbar = false;
            windows.Add(window);
            return window;
        }

        private Button Button(string text, Action press)
        {
            var button = new Button { Content = text };
            button.Click += (_, _) =>
            {
                Happened(text);
                press();
            };
            return button;
        }

        /// <summary>A modal question, as NINA opens them; its answer is reported once it is closed.</summary>
        private void Ask(string title, Action<Window>? yes = null, ICommand? close = null) => ui.BeginInvoke(() =>
        {
            CustomWindow window = Outside(new CustomWindow { Title = title });
            window.CloseCommand = close ?? new DialogModels.Command(window.Close);
            window.Content = new StackPanel
            {
                Children =
                {
                    Button("Yes", () => (yes ?? (w => w.DialogResult = true))(window)),
                    Button("No", () => window.DialogResult = false)
                }
            };
            bool? answer = window.ShowDialog();
            Happened($"{title}: {answer}");
        });

        private void Show(Func<Window> create) => ui.Invoke(() => Outside(create()).Show());

        private async Task<IReadOnlyList<OpenDialog>> Open(params string[] titles)
        {
            IReadOnlyList<OpenDialog> dialogs = [];
            for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(10); await Task.Delay(10))
            {
                dialogs = await host.ReadAsync();
                if (dialogs.Select(d => d.Title).SequenceEqual(titles)) return dialogs;
            }
            Assert.Fail($"Open: {string.Join(", ", dialogs.Select(d => d.Title))}");
            return dialogs;
        }

        private static string Id(OpenDialog dialog, string button) => dialog.Buttons.Single(b => b.Text == button).Id;

        [Fact]
        public async Task A_dialog_behind_a_modal_one_can_neither_be_answered_nor_closed()
        {
            Ask("Outer");
            OpenDialog before = (await Open("Outer"))[0];
            Assert.True(before.CanClose);
            Ask("Inner");
            IReadOnlyList<OpenDialog> dialogs = await Open("Outer", "Inner");
            Assert.Empty(dialogs[0].Buttons);
            Assert.False(dialogs[0].CanClose);
            Assert.Equal(DialogOutcome.NoSuchButton, await host.AnswerAsync(before.Id, Id(before, "Yes")));
            Assert.Equal(DialogOutcome.CannotClose, await host.CloseAsync(before.Id));
            Assert.Empty(Events);

            Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(dialogs[1].Id, Id(dialogs[1], "No")));
            OpenDialog after = (await Open("Outer"))[0];
            Assert.Equal(before.Buttons, after.Buttons);
            Assert.True(after.CanClose);
            Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(before.Id, Id(before, "Yes")));
            Assert.Equal(["No", "Inner: False", "Yes", "Outer: True"], Events);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Whoever_comes_first_answers_and_the_other_one_does_nothing(bool userFirst)
        {
            Ask("Question");
            OpenDialog dialog = (await Open("Question"))[0];
            // Both wait for the same moment
            _ = ui.InvokeAsync(() => Thread.Sleep(300));
            if (userFirst) AnswerAsUser();
            Task<DialogOutcome> answer = host.AnswerAsync(dialog.Id, Id(dialog, "Yes"));
            if (!userFirst) AnswerAsUser();

            Assert.Equal(userFirst ? DialogOutcome.NotOpen : DialogOutcome.Done, await answer);
            await Open();
            Assert.Equal(userFirst ? ["Question: False"] : ["Yes", "Question: True"], Events);

            // Before anything else, as a click that has been waiting in the queue
            void AnswerAsUser() => ui.InvokeAsync(() =>
            {
                if (windows[0].IsVisible) windows[0].DialogResult = false;
            });
        }

        [Fact]
        public async Task A_button_that_opens_another_dialog_answers_at_once_and_cannot_be_pressed_again()
        {
            Ask("Outer", _ => AskWithinTheClick("Sure?"));
            OpenDialog outer = (await Open("Outer"))[0];
            var waited = Stopwatch.StartNew();
            Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(outer.Id, Id(outer, "Yes")));
            Assert.InRange(waited.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(3));
            Assert.Equal(DialogOutcome.NoSuchButton, await host.AnswerAsync(outer.Id, Id(outer, "Yes")));

            OpenDialog sure = (await Open("Outer", "Sure?"))[1];
            Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(sure.Id, Id(sure, "Yes")));
            await Open("Outer");
            Assert.Equal(["Yes", "Yes", "Sure?: True"], Events);
            Assert.Empty(log);
        }

        /// <summary>The handler of the click goes on only after the answer.</summary>
        private void AskWithinTheClick(string title)
        {
            Window window = Outside(new Window { Title = title });
            window.Content = Button("Yes", () => window.DialogResult = true);
            Happened($"{title}: {window.ShowDialog()}");
        }

        [Fact]
        public async Task A_handler_that_throws_is_an_error_of_the_command_and_not_of_NINA()
        {
            bool broken = true;
            Ask("Question", window =>
            {
                if (broken) throw new InvalidOperationException("driver gone");
                window.DialogResult = true;
            });
            OpenDialog dialog = (await Open("Question"))[0];
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.AnswerAsync(dialog.Id, Id(dialog, "Yes")));
            Assert.Equal("driver gone", error.Message);
            broken = false;
            Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(dialog.Id, Id(dialog, "Yes")));
            Assert.Empty(unhandled);
        }

        [Fact]
        public async Task A_handler_that_throws_after_the_answer_is_logged()
        {
            Ask("Outer", _ =>
            {
                AskWithinTheClick("Sure?");
                throw new InvalidOperationException("driver gone");
            });
            OpenDialog outer = (await Open("Outer"))[0];
            Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(outer.Id, Id(outer, "Yes")));
            OpenDialog sure = (await Open("Outer", "Sure?"))[1];
            await host.AnswerAsync(sure.Id, Id(sure, "Yes"));
            Assert.True(SpinWait.SpinUntil(() => { lock (gate) return log.Count > 0; }, TimeSpan.FromSeconds(10)));
            Assert.Contains("driver gone", Assert.Single(log));
            Assert.Empty(unhandled);
        }

        [Fact]
        public async Task A_handler_that_hangs_was_pressed_and_the_next_command_is_not_carried_out_later()
        {
            using var hang = new ManualResetEventSlim();
            Ask("Question", _ => hang.Wait(TimeSpan.FromSeconds(30)));
            OpenDialog dialog = (await Open("Question"))[0];
            Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(dialog.Id, Id(dialog, "Yes")));
            Assert.Equal(DialogOutcome.NotResponding, await host.AnswerAsync(dialog.Id, Id(dialog, "No")));
            hang.Set();
            await Open("Question");
            Assert.Equal(["Yes"], Events);
        }

        [Fact]
        public async Task A_command_that_NINA_shuts_down_under_was_not_carried_out()
        {
            Ask("Question");
            OpenDialog dialog = (await Open("Question"))[0];
            _ = ui.InvokeAsync(() => Thread.Sleep(300));
            Task<DialogOutcome> answer = host.AnswerAsync(dialog.Id, Id(dialog, "Yes"));
            ui.BeginInvokeShutdown(DispatcherPriority.Send);
            Assert.Equal(DialogOutcome.NotResponding, await answer.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.DoesNotContain("Yes", Events);
        }

        [Fact]
        public async Task A_dialog_that_closes_a_moment_after_the_click_is_gone_when_the_answer_comes()
        {
            // As the window service of NINA does it
            Ask("Question", window => ui.BeginInvoke(window.Close));
            OpenDialog dialog = (await Open("Question"))[0];
            Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(dialog.Id, Id(dialog, "Yes")));
            Assert.Equal(DialogOutcome.NotOpen, await host.AnswerAsync(dialog.Id, Id(dialog, "No")));
            Assert.Equal(["Yes", "Question: False"], Events);
        }

        [Fact]
        public async Task A_press_does_all_that_a_click_does()
        {
            // The command of a view model, and a cancel button that only has the closing WPF gives it
            _ = ui.BeginInvoke(() =>
            {
                Window window = Outside(new Window { Title = "Question" });
                window.Content = new StackPanel
                {
                    Children =
                    {
                        new Button { Content = "Refresh", Command = new DialogModels.Command(() => Happened("command")) },
                        new Button { Content = "Cancel", IsCancel = true }
                    }
                };
                Happened($"{window.ShowDialog()}");
            });
            OpenDialog dialog = (await Open("Question"))[0];
            Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(dialog.Id, Id(dialog, "Refresh")));
            Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(dialog.Id, Id(dialog, "Cancel")));
            Assert.Equal(["command", "False"], Events);
        }

        private sealed class CloseCommand(Func<bool> canExecute, Action execute) : ICommand
        {
            public event EventHandler? CanExecuteChanged { add { } remove { } }
            public bool CanExecute(object? parameter) => canExecute();
            public void Execute(object? parameter) => execute();
        }

        [Fact]
        public async Task Close_is_offered_only_while_the_command_allows_it_and_its_failure_is_reported()
        {
            bool possible = false;
            Ask("Busy", close: new CloseCommand(() => possible, () => throw new InvalidOperationException("driver gone")));
            OpenDialog dialog = (await Open("Busy"))[0];
            Assert.False(dialog.CanClose);
            Assert.Equal(DialogOutcome.CannotClose, await host.CloseAsync(dialog.Id));

            possible = true;
            Assert.True((await Open("Busy"))[0].CanClose);
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.CloseAsync(dialog.Id));
            Assert.Empty(unhandled);
        }

        [Fact]
        public async Task A_close_command_that_cannot_say_whether_it_is_possible_costs_nothing_else()
        {
            Ask("Broken", close: new CloseCommand(() => throw new InvalidOperationException("driver gone"), () => { }));
            OpenDialog dialog = (await Open("Broken"))[0];
            Assert.False(dialog.CanClose);
            Assert.Equal(2, dialog.Buttons.Count);
        }

        [Fact]
        public async Task Only_dialogs_are_in_the_list()
        {
            Show(() => main = new Window { Title = "NINA" });
            Show(() => new NotificationHostWindow { Title = "Notifications" });
            Show(() => new AvalonDock.Controls.LayoutAnchorableFloatingWindowControl { Title = "Panel" });
            Show(() => new Window { Title = "Dialog" });
            Show(() => new CustomWindow { Title = "Of the window service" });
            Show(() => new Window { Title = "Closed" });
            ui.Invoke(() => windows[^1].Hide());
            await Open("Dialog", "Of the window service");
        }

        [Fact]
        public async Task A_window_full_of_things_costs_no_more_than_the_limits()
        {
            Show(() =>
            {
                var rows = new StackPanel();
                for (int i = 1; i <= 30; i++) rows.Children.Add(new Button { Content = $"{i}" });
                return new Window { Title = "Buttons", Content = rows };
            });
            Show(() =>
            {
                var rows = new StackPanel();
                for (int i = 0; i < DialogHost.MaximumElements; i++) rows.Children.Add(new Border());
                rows.Children.Add(new Button { Content = "Too far down" });
                rows.Children.Insert(0, new Button { Content = "At the top" });
                return new Window { Title = "Elements", Content = rows };
            });
            IReadOnlyList<OpenDialog> dialogs = await Open("Buttons", "Elements");
            Assert.Equal(Enumerable.Range(1, DialogHost.MaximumButtons).Select(i => $"{i}"), dialogs[0].Buttons.Select(b => b.Text));
            Assert.Equal(["At the top"], dialogs[1].Buttons.Select(b => b.Text));
        }
    }
}
