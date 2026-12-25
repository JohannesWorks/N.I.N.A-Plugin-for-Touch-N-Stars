using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using Microsoft.AspNetCore.SignalR;
using NINA.Core.Model;
using NINA.Core.SignalR;
using NINA.Core.Utility.Notification;
using NINA.Core.Utility.WindowService;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using TouchNStars.Server.V3.Platform;
using Xunit;

namespace TouchNStars.Tests.V3.Pins;

/// <summary>Dialogs and message boxes in the lists of PINS itself.</summary>
[Collection(HostCollection.Name)]
public sealed class DialogHostTests : IDisposable
{
    private static readonly FieldInfo Broadcaster =
        typeof(MyMessageBoxBroadcaster).GetField("_instance", BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly object? previous = Broadcaster.GetValue(null);
    private readonly List<string> log = new();
    private readonly DialogHost host;

    public DialogHostTests()
    {
        DialogService.CloseAllDialogs();
        host = new DialogHost(log.Add);
        IClientProxy clients = InterfaceFake.Create<IClientProxy>((_, _) => null);
        IHubClients all = InterfaceFake.Create<IHubClients>((_, _) => clients);
        _ = new MyMessageBoxBroadcaster(InterfaceFake.Create<IHubContext<MyMessageBoxHub>>((_, _) => all));
    }

    public void Dispose()
    {
        DialogService.CloseAllDialogs();
        Broadcaster.SetValue(null, previous);
        Assert.Empty(MyMessageBoxBroadcaster.GetActiveMessageBoxes());
        Assert.Empty(log);
    }

    /// <summary>As the window service does it on Linux; on Windows it would open a window.</summary>
    private static void Show(object content, string title, ICommand? close = null, Action<bool>? closed = null, WindowService? service = null) =>
        typeof(WindowService).GetMethod("ShowViaDialogService", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(service ?? new WindowService(), [content, title, close, closed]);

    private static Task<MessageBoxResult> Ask(MessageBoxButton buttons, MessageBoxResult otherwise, CancellationToken end = default) =>
        MyMessageBoxBroadcaster.Instance.ShowMessageBoxAsync("Continue the sequence?", "Meridian Flip", buttons, otherwise, default, end);

    private async Task<OpenDialog> Only() => Assert.Single(await host.ReadAsync());

    [Fact]
    public async Task They_match_the_fixture()
    {
        Show(DialogModels.PlateSolving(), "Slew and center");
        await Task.Delay(20); // the order is that of the clock
        Show(DialogModels.MeridianFlip(), "Automated Meridian Flip");
        await Task.Delay(20);
        Show(DialogModels.Rotator(), "Rotation required");
        await Task.Delay(20);
        Task<MessageBoxResult> asked = Ask(MessageBoxButton.YesNo, MessageBoxResult.Yes);
        await DialogModels.AssertMatchFixture(host);
        await host.AnswerAsync((await host.ReadAsync())[^1].Id, "No");
        Assert.Equal(MessageBoxResult.No, await asked);
    }

    [Fact]
    public async Task The_oldest_is_first_whatever_kind_it_is()
    {
        using var end = new CancellationTokenSource();
        Task<MessageBoxResult> asked = Ask(MessageBoxButton.OK, MessageBoxResult.OK, end.Token);
        await Task.Delay(20);
        Show(new object(), "Later");
        Assert.Equal(["Meridian Flip", "Later"], (await host.ReadAsync()).Select(d => d.Title));
        end.Cancel();
        await asked;
        Assert.Equal("Later", (await Only()).Title);
    }

    [Theory]
    [InlineData(MessageBoxButton.OK, MessageBoxResult.OK, "OK*")]
    [InlineData(MessageBoxButton.OKCancel, MessageBoxResult.Cancel, "OK,Cancel*x")]
    [InlineData(MessageBoxButton.YesNo, MessageBoxResult.Yes, "Yes*,Nox")]
    [InlineData(MessageBoxButton.YesNoCancel, MessageBoxResult.No, "Yes,No*,Cancelx")]
    public async Task A_message_box_offers_its_buttons_and_returns_the_pressed_one(MessageBoxButton buttons, MessageBoxResult otherwise, string expected)
    {
        foreach (string button in expected.Split(',').Select(b => b.TrimEnd('x', '*')))
        {
            Task<MessageBoxResult> asked = Ask(buttons, otherwise);
            OpenDialog box = await Only();
            Assert.False(box.CanClose);
            Assert.Equal(expected, string.Join(",", box.Buttons.Select(b => b.Id + (b.IsDefault ? "*" : "") + (b.IsCancel ? "x" : ""))));
            Assert.Equal(DialogOutcome.CannotClose, await host.CloseAsync(box.Id));
            Assert.Equal(DialogOutcome.NoSuchButton, await host.AnswerAsync(box.Id, "Retry"));
            Assert.Equal(DialogOutcome.NoSuchButton, await host.AnswerAsync(box.Id, button.ToLowerInvariant()));
            Assert.False(asked.IsCompleted);

            Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(box.Id, button));
            // Although PINS may still have it in its list
            Assert.Empty(await host.ReadAsync());
            Assert.Equal(DialogOutcome.NotOpen, await host.AnswerAsync(box.Id, button));
            Assert.Equal(button, (await asked).ToString());
        }
    }

    [Fact]
    public async Task A_message_box_answered_elsewhere_is_gone()
    {
        Task<MessageBoxResult> asked = Ask(MessageBoxButton.YesNo, MessageBoxResult.No);
        OpenDialog box = await Only();
        await MyMessageBoxBroadcaster.Instance.HandleMessageBoxResponseAsync(box.Id, "Yes");
        await asked;
        Assert.Empty(await host.ReadAsync());
        Assert.Equal(DialogOutcome.NotOpen, await host.AnswerAsync(box.Id, "No"));
        Assert.Equal(DialogOutcome.NotOpen, await host.CloseAsync(box.Id));
    }

    private sealed class Model
    {
        public readonly List<string> Pressed = new();
        public string Message => "What now?";
        public ICommand ContinueCommand => new DialogModels.Command(() => Pressed.Add("Continue"));
        public ICommand CancelCommand => new DialogModels.Command(() => Pressed.Add("Cancel"));
    }

    [Fact]
    public async Task A_button_runs_its_command_and_closes_its_dialog_only()
    {
        var one = new Model();
        var other = new Model();
        Show(one, "One");
        Show(other, "Other");
        OpenDialog first = (await host.ReadAsync()).Single(d => d.Title == "One");
        Assert.Equal(["Continue", "Cancel"], first.Buttons.Select(b => b.Id));
        Assert.Equal("What now?", first.Text);
        // Not even by its other names in PINS
        Assert.Equal(DialogOutcome.NoSuchButton, await host.AnswerAsync(first.Id, "PART_CloseButton"));
        Assert.Equal(DialogOutcome.NoSuchButton, await host.AnswerAsync(first.Id, "continue"));

        Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(first.Id, "Continue"));
        Assert.Equal(["Continue"], one.Pressed);
        Assert.Empty(other.Pressed);
        Assert.Equal("Other", (await Only()).Title);
        Assert.Equal(DialogOutcome.NotOpen, await host.AnswerAsync(first.Id, "Continue"));
        Assert.Equal(["Continue"], one.Pressed);
    }

    [Fact]
    public async Task Close_does_what_the_X_of_the_window_does()
    {
        var model = new Model();
        var happened = new List<string>();
        Show(model, "One", new DialogModels.Command(() => happened.Add("close command")), result => happened.Add($"result {result}"));
        OpenDialog dialog = await Only();
        Assert.True(dialog.CanClose);
        Assert.Equal(DialogOutcome.Done, await host.CloseAsync(dialog.Id));
        Assert.Equal(["result False", "close command"], happened);
        Assert.Empty(model.Pressed);
        Assert.Empty(await host.ReadAsync());
        Assert.Equal(DialogOutcome.NotOpen, await host.CloseAsync(dialog.Id));
    }

    /// <summary>
    /// The hidden close button of PINS closes the newer one instead. Only on Linux: on Windows it looks for a window.
    /// </summary>
    [Fact]
    public async Task Close_leaves_a_newer_dialog_of_the_same_window_service_alone()
    {
        var service = new WindowService();
        Show(new Model(), "Older", service: service);
        Show(new Model(), "Newer", service: service);
        OpenDialog older = (await host.ReadAsync()).Single(d => d.Title == "Older");
        Assert.Equal(DialogOutcome.Done, await host.CloseAsync(older.Id));
        Assert.Equal("Newer", (await Only()).Title);
    }

    private sealed class WithoutText;

    [Fact]
    public async Task The_message_of_the_host_is_shown_but_never_the_name_of_a_class()
    {
        int id = DialogService.RegisterDialog("Generic", "from the host", dataContext: new WithoutText());
        Assert.Equal("from the host", (await Only()).Text);
        DialogService.UpdateDialogMessage(id, new ApplicationStatus { Status = "Solving" }.ToString());
        Assert.Null((await Only()).Text);
    }

    [Fact]
    public async Task Of_buttons_that_PINS_cannot_tell_apart_only_the_one_it_would_press_is_offered()
    {
        int id = DialogService.RegisterDialog("Generic", "text");
        var pressed = new List<string>();
        DialogService.AddButton(id, "btnOk", "Apply", onClick: () => pressed.Add("first"));
        DialogService.AddButton(id, "apply", "Later", onClick: () => pressed.Add("second"));
        OpenDialog dialog = await Only();
        Assert.Equal("text", dialog.Text);
        Assert.Equal(["btnOk"], dialog.Buttons.Select(b => b.Id));
        Assert.Equal(DialogOutcome.NoSuchButton, await host.AnswerAsync(dialog.Id, "apply"));
        Assert.Equal(DialogOutcome.Done, await host.AnswerAsync(dialog.Id, "btnOk"));
        Assert.Equal(["first"], pressed);
    }
}

[Collection(HostCollection.Name)]
public sealed class MessagesTests : IDisposable
{
    private readonly Notification.NotificationBroadcaster? previous = Notification.Broadcaster;
    private readonly ManualTimeProvider time = new();
    private readonly LiveState state;
    private readonly MessagesSource source;
    private readonly List<string> log = new();

    public MessagesTests()
    {
        Notification.Broadcaster = null;
        state = new LiveState(V3Platform.Capabilities, time);
        source = new MessagesSource(state, log.Add, time);
        source.Start();
        Second();
    }

    public void Dispose()
    {
        source.Dispose();
        state.Dispose();
        Notification.Broadcaster = previous;
        Assert.Empty(log);
    }

    private void Second() => time.Advance(TimeSpan.FromSeconds(1));

    private JsonArray Messages => JsonNode.Parse(state.GetStateJson())!["topics"]!["messages"]!.AsArray();

    [Fact]
    public void They_match_the_fixture()
    {
        Assert.Empty(Messages);
        Notification.ShowInformation("Sequence started", TimeSpan.FromSeconds(5));
        Send(new NotificationMessage { Type = NotificationType.Success, Title = "Autofocus", Message = "Finished at 12000", Lifetime = TimeSpan.FromSeconds(5) });
        Notification.ShowWarning("Guide star lost", TimeSpan.FromSeconds(10));
        Notification.ShowError("Failed to download image");
        Second();
        JsonArray messages = Messages;
        JsonArray expected = ContractFixtures.Read("topics/messages.open.pins.json").AsArray();
        for (int i = 0; i < messages.Count; i++)
        {
            Assert.InRange(DateTime.UtcNow - (DateTime)messages[i]!["time"]!.GetValue<DateTimeOffset>().UtcDateTime, TimeSpan.Zero, TimeSpan.FromMinutes(1));
            messages[i]!["time"] = expected[i]!["time"]!.DeepClone();
        }
        ContractFixtures.AssertMatches("topics/messages.open.pins.json", messages.ToJsonString());
    }

    private static void Send(NotificationMessage message) => Notification.Broadcaster(message);

    [Fact]
    public void The_clients_of_the_host_still_get_theirs_and_may_come_later()
    {
        var received = new List<string>();
        // As NINA/Program.cs does it, some time after the plugin has started
        Notification.Broadcaster = message => { received.Add(message.Message); return Task.CompletedTask; };
        Second();
        Second();
        Notification.ShowInformation("one");
        Second();
        Assert.Equal(["one"], received);
        Assert.Equal(["one"], Messages.Select(m => (string)m!["text"]!));

        source.Dispose();
        Notification.ShowInformation("two");
        Assert.Equal(["one", "two"], received);
        Assert.Single(Notification.Broadcaster.GetInvocationList());
    }

    [Fact]
    public void Only_the_last_ones_are_kept_and_the_ids_go_on()
    {
        for (int i = 1; i <= MessagesSource.Kept + 5; i++) Notification.ShowInformation($"{i}");
        Second();
        Assert.Equal(Enumerable.Range(6, MessagesSource.Kept).Select(i => (long)i), Messages.Select(m => (long)m!["id"]!));
        Assert.Equal("6", (string)Messages[0]!["text"]!);
    }

    [Fact]
    public void After_the_end_nobody_is_left_behind()
    {
        Assert.NotNull(Notification.Broadcaster);
        source.Dispose();
        Second();
        Assert.Null(Notification.Broadcaster);
    }
}

[Collection(HostCollection.Name)]
public sealed class ProgressTests : IDisposable
{
    private readonly SignalRProgressBroadcaster broadcaster;
    private readonly HashSet<string> sources = new();

    public ProgressTests()
    {
        IClientProxy clients = InterfaceFake.Create<IClientProxy>((_, _) => null);
        IHubClients all = InterfaceFake.Create<IHubClients>((_, _) => clients);
        broadcaster = new SignalRProgressBroadcaster(InterfaceFake.Create<IHubContext<ProgressHub>>((_, _) => all));
    }

    public void Dispose()
    {
        foreach (string source in sources) _ = broadcaster.BroadcastProgressAsync(new ProgressMessage { Source = source });
    }

    private Task Send(ProgressMessage message)
    {
        sources.Add(message.Source);
        return broadcaster.BroadcastProgressAsync(message);
    }

    [Fact]
    public async Task It_matches_the_fixture()
    {
        await Send(new ProgressMessage
        {
            State = "create", Source = "Meridian Flip", Status = "Stopping autoguider", Timestamp = new DateTime(2026, 12, 25, 21, 33, 1, DateTimeKind.Utc)
        });
        await Send(new ProgressMessage
        {
            State = "update", Source = "Imaging", Timestamp = new DateTime(2026, 12, 25, 21, 33, 0, DateTimeKind.Utc),
            Status = "Exposing", Progress = 12, MaxProgress = 300, ProgressType = ApplicationStatus.StatusProgressType.ValueOfMaxValue,
            Status3 = "Light", Progress3 = 3, MaxProgress3 = 20, ProgressType3 = ApplicationStatus.StatusProgressType.ValueOfMaxValue
        });
        ContractFixtures.AssertMatches("topics/progress.open.pins.json", ContractJson.Serialize(await ProgressTopic.Read()));

        await Send(new ProgressMessage { State = "delete", Source = "Imaging" });
        await Send(new ProgressMessage { State = "update", Source = "Meridian Flip", Status = "", Status2 = null });
        Assert.Equal("[]", ContractJson.Serialize(await ProgressTopic.Read()));
    }

    [Theory]
    [InlineData(ApplicationStatus.StatusProgressType.Percent, 0.5, 7, 0.5, 1.0)]
    [InlineData(ApplicationStatus.StatusProgressType.ValueOfMaxValue, 0, 7, 0.0, 7.0)]
    [InlineData(ApplicationStatus.StatusProgressType.ValueOfMaxValue, 0, 0, null, null)]
    [InlineData(ApplicationStatus.StatusProgressType.ValueOfMaxValue, 1, -1, null, null)]
    [InlineData(ApplicationStatus.StatusProgressType.Percent, 0.5, 0, 0.5, 1.0)]
    [InlineData(ApplicationStatus.StatusProgressType.Percent, -1, 1, null, null)]
    [InlineData(ApplicationStatus.StatusProgressType.Percent, double.NaN, 1, null, null)]
    [InlineData(ApplicationStatus.StatusProgressType.Percent, double.PositiveInfinity, 1, null, null)]
    public void What_is_not_known_is_left_out(ApplicationStatus.StatusProgressType type, double value, int max, double? expected, double? expectedMax) =>
        Assert.Equal(new ProgressLine(2, "text", expected, expectedMax), ProgressLine.From(2, "text", type, value, max));
}
