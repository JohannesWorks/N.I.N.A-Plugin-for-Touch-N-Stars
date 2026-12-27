using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using EmbedIO;
using TouchNStars.Server;
using TouchNStars.Server.V3;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>Dialogs that only exist in the test, with buttons that count.</summary>
internal sealed class FakeDialogHost : IDialogHost
{
    private readonly object gate = new();
    private readonly List<OpenDialog> open = new();

    public ConcurrentQueue<string> Pressed { get; } = new();
    /// <summary>What happens while a button is pressed.</summary>
    public Func<Task> WhilePressing = () => Task.CompletedTask;
    public Exception? ReadFailure;

    public void Open(string id, bool canClose, params string[] buttons)
    {
        lock (gate)
        {
            open.Add(new OpenDialog(id, "Some.Dialog", $"Dialog {id}", null,
                buttons.Select(b => new DialogButton(b, b, false, false)).ToArray(), canClose));
        }
    }

    /// <summary>Answered on the computer, or closed by itself.</summary>
    public void Close(string id)
    {
        lock (gate) open.RemoveAll(dialog => dialog.Id == id);
    }

    public Task<IReadOnlyList<OpenDialog>> ReadAsync()
    {
        if (ReadFailure != null) throw ReadFailure;
        lock (gate) return Task.FromResult<IReadOnlyList<OpenDialog>>(open.ToArray());
    }

    public Task<DialogOutcome> AnswerAsync(string dialogId, string buttonId) =>
        Press(dialogId, dialog => dialog.Buttons.Any(b => b.Id == buttonId), DialogOutcome.NoSuchButton, buttonId);

    public Task<DialogOutcome> CloseAsync(string dialogId) => Press(dialogId, dialog => dialog.CanClose, DialogOutcome.CannotClose, "X");

    private async Task<DialogOutcome> Press(string id, Func<OpenDialog, bool> possible, DialogOutcome otherwise, string what)
    {
        lock (gate)
        {
            if (open.Find(d => d.Id == id) is not { } dialog) return DialogOutcome.NotOpen;
            if (!possible(dialog)) return otherwise;
        }
        Pressed.Enqueue($"{id}:{what}");
        await WhilePressing();
        Close(id);
        return DialogOutcome.Done;
    }
}

/// <summary>The dialog commands over HTTP. What NINA and PINS do with them is tested with their hosts.</summary>
[Collection(HostCollection.Name)]
public sealed class DialogApiTests : IAsyncLifetime
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly FakeDialogHost host = new();
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly int port = TestPort.Free();
    private V3Server v3 = null!;
    private WebServer server = null!;
    private string session = "";

    public async Task InitializeAsync()
    {
        http.BaseAddress = new Uri($"http://127.0.0.1:{port}/");
        v3 = new V3Server(new FakeRig().Mediators, host, "no such folder", usbDrives: new FakeUsbDrives());
        server = v3.AddModules(new WebServer(o => o.WithUrlPrefix(http.BaseAddress.ToString()).WithMode(HttpListenerMode.EmbedIO))
            .WithModule(new CustomHeaderModule()));
        _ = server.RunAsync(lifetime.Token);
        while (server.State != WebServerState.Listening) await Task.Delay(10);
        v3.Start();
        session = (string)(await State())["session"]!;
    }

    public Task DisposeAsync()
    {
        v3.Dispose();
        lifetime.Cancel();
        server.Dispose();
        http.Dispose();
        return Task.CompletedTask;
    }

    private async Task<JsonNode> State() => JsonNode.Parse(await http.GetStringAsync("api/v3/state"))!;

    /// <summary>The ids a client sees, once they are what is expected.</summary>
    private async Task WaitForDialogs(params string[] expected)
    {
        string[] ids = [];
        for (int i = 0; i < 250; i++)
        {
            ids = ((await State())["topics"]!["dialogs"] as JsonArray)?.Select(d => (string)d!["id"]!).ToArray() ?? ["none yet"];
            if (ids.SequenceEqual(expected.Select(id => $"{session}-{id}"))) return;
            await Task.Delay(20);
        }
        Assert.Fail($"Open: {string.Join(", ", ids)}");
    }

    private async Task<(int Status, JsonNode Body)> Post(string path, string body)
    {
        using HttpResponseMessage response = await http.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal("no-store", response.Headers.GetValues("Cache-Control").Single());
        return ((int)response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
    }

    private Task<(int Status, JsonNode Body)> Answer(string id, string button, string? requestId = null) =>
        Post($"api/v3/dialogs/{session}-{id}/answer", new JsonObject { ["requestId"] = requestId ?? Guid.NewGuid().ToString(), ["button"] = button }.ToJsonString());

    private Task<(int Status, JsonNode Body)> Close(string id, string? requestId = null) =>
        Post($"api/v3/dialogs/{session}-{id}/close", new JsonObject { ["requestId"] = requestId ?? Guid.NewGuid().ToString() }.ToJsonString());

    private static void AssertError(int status, string code, (int Status, JsonNode Body) answer)
    {
        Assert.Equal(status, answer.Status);
        ContractFixtures.AssertMatches($"errors/{code}.json", answer.Body.ToJsonString());
    }

    [Theory]
    [InlineData("answer", "2:Cancel")]
    [InlineData("close", "2:X")]
    public async Task The_commands_match_the_fixtures(string command, string pressed)
    {
        host.Open("1", true, "Cancel");
        host.Open("2", true, "Continue", "Cancel");
        JsonNode fixture = ContractFixtures.Read($"commands/dialogs.{command}.json");
        string path = ((string)fixture["path"]!).Replace("b1f0c2d4e6a8", session).TrimStart('/');
        using HttpResponseMessage response = await http.SendAsync(new HttpRequestMessage(new HttpMethod((string)fixture["method"]!), path)
        {
            Content = new StringContent(fixture["body"]!.ToJsonString())
        });
        Assert.Equal((int)fixture["status"]!, (int)response.StatusCode);
        Assert.Equal(fixture["answer"]!.ToJsonString(), await response.Content.ReadAsStringAsync());
        Assert.Equal([pressed], host.Pressed);
    }

    [Fact]
    public async Task An_open_dialog_is_in_the_state_until_it_is_answered()
    {
        await WaitForDialogs();
        host.Open("1", false, "Yes", "No");
        host.Open("2", false, "OK");
        await WaitForDialogs("1", "2");
        // The app was closed and is opened again
        await WaitForDialogs("1", "2");
        Assert.Equal(200, (await Answer("1", "Yes")).Status);
        await WaitForDialogs("2");
        // On the computer
        host.Close("2");
        await WaitForDialogs();
        Assert.Equal(["1:Yes"], host.Pressed);
    }

    [Fact]
    public async Task Every_client_hears_of_opening_and_of_the_answer_of_another_one()
    {
        await WaitForDialogs();
        using var one = new ClientWebSocket();
        using var other = new ClientWebSocket();
        foreach (ClientWebSocket socket in (ClientWebSocket[])[one, other])
        {
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/events"), CancellationToken.None);
        }
        host.Open("1", false, "Yes");
        Assert.Single(await NextDialogs(one));
        Assert.Single(await NextDialogs(other));
        await Answer("1", "Yes");
        Assert.Empty(await NextDialogs(one));
        Assert.Empty(await NextDialogs(other));

        static async Task<JsonArray> NextDialogs(ClientWebSocket socket)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var buffer = new byte[100_000];
            while (true)
            {
                WebSocketReceiveResult received = await socket.ReceiveAsync(buffer, timeout.Token);
                JsonNode message = JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, received.Count))!;
                if ((string?)message["topic"] != "dialogs") continue;
                Assert.Equal("changed", (string?)message["type"]);
                return message["data"]!.AsArray();
            }
        }
    }

    [Fact]
    public async Task A_dialog_that_is_gone_takes_no_answer_and_no_other_dialog_gets_it()
    {
        host.Open("1", true, "Yes");
        await Answer("1", "Yes");
        host.Open("2", true, "Yes");
        AssertError(404, "dialogs.notOpen", await Answer("1", "Yes"));
        AssertError(404, "dialogs.notOpen", await Close("1"));
        Assert.Equal(["1:Yes"], host.Pressed);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("000000000000-1")]
    [InlineData("current")]
    public async Task Only_the_complete_id_of_this_session_counts(string id)
    {
        host.Open("1", true, "Yes");
        AssertError(404, "dialogs.notOpen", await Post($"api/v3/dialogs/{id}/answer", """{"requestId":"a","button":"Yes"}"""));
        AssertError(404, "dialogs.notOpen", await Post($"api/v3/dialogs/{id}/close", """{"requestId":"b"}"""));
        Assert.Empty(host.Pressed);
    }

    [Fact]
    public async Task What_the_dialog_does_not_offer_is_refused()
    {
        host.Open("1", false, "Yes");
        AssertError(409, "dialogs.noSuchButton", await Answer("1", "Retry"));
        AssertError(409, "dialogs.cannotClose", await Close("1"));
        Assert.Empty(host.Pressed);
    }

    [Fact]
    public async Task Of_two_clients_at_the_same_time_only_one_presses()
    {
        host.Open("1", true, "Yes", "No");
        host.Open("2", true, "OK");
        var pressing = new TaskCompletionSource();
        host.WhilePressing = () => pressing.Task;
        Task<(int, JsonNode)> first = Answer("1", "Yes");
        await WaitForPress(1);
        AssertError(409, "dialogs.beingAnswered", await Answer("1", "No"));
        AssertError(409, "dialogs.beingAnswered", await Close("1"));

        // Another dialog has nothing to do with it
        Task<(int Status, JsonNode)> elsewhere = Answer("2", "OK");
        await WaitForPress(2);
        pressing.SetResult();
        Assert.Equal(200, (await first).Item1);
        Assert.Equal(200, (await elsewhere).Status);
        AssertError(404, "dialogs.notOpen", await Answer("1", "No"));
        Assert.Equal(["1:Yes", "2:OK"], host.Pressed);
    }

    private async Task WaitForPress(int count)
    {
        for (int i = 0; i < 500 && host.Pressed.Count < count; i++) await Task.Delay(10);
        Assert.Equal(count, host.Pressed.Count);
    }

    [Fact]
    public async Task A_repeated_request_presses_once_and_gets_the_same_answer()
    {
        host.Open("1", true, "Yes");
        var pressing = new TaskCompletionSource();
        host.WhilePressing = () => pressing.Task;
        Task<(int Status, JsonNode)> first = Answer("1", "Yes", "same");
        await WaitForPress(1);
        Task<(int Status, JsonNode)> second = Answer("1", "Yes", "same");
        pressing.SetResult();
        Assert.Equal(200, (await first).Status);
        Assert.Equal(200, (await second).Status);
        Assert.Equal(200, (await Answer("1", "Yes", "same")).Status);
        Assert.Single(host.Pressed);

        // The same id for something else is a mistake of the client
        (int status, JsonNode body) = await Answer("1", "No", "same");
        Assert.Equal((400, "request.invalid"), (status, (string?)body["code"]));
        (status, body) = await Close("1", "same");
        Assert.Equal((400, "request.invalid"), (status, (string?)body["code"]));
        Assert.Single(host.Pressed);
    }

    [Fact]
    public async Task A_button_that_fails_is_an_error_and_the_dialog_can_be_answered_again()
    {
        host.Open("1", true, "Yes");
        host.WhilePressing = () => throw new InvalidOperationException("driver gone");
        AssertError(500, "server.unexpected", await Answer("1", "Yes"));
        host.WhilePressing = () => Task.CompletedTask;
        Assert.Equal(200, (await Answer("1", "Yes")).Status);
    }

    [Theory]
    [InlineData("answer", "")]
    [InlineData("answer", "Yes")]
    [InlineData("answer", "null")]
    [InlineData("answer", "[]")]
    [InlineData("answer", "{}")]
    [InlineData("answer", """{"button":"Yes"}""")]
    [InlineData("answer", """{"requestId":"","button":"Yes"}""")]
    [InlineData("answer", """{"requestId":7,"button":"Yes"}""")]
    [InlineData("answer", """{"requestId":"a"}""")]
    [InlineData("answer", """{"requestId":"a","button":" "}""")]
    [InlineData("close", "{}")]
    public async Task A_body_without_what_the_command_needs_is_invalid(string command, string body)
    {
        host.Open("1", true, "Yes");
        (int status, JsonNode error) = await Post($"api/v3/dialogs/{session}-1/{command}", body);
        Assert.Equal((400, "request.invalid"), (status, (string?)error["code"]));
        Assert.Empty(host.Pressed);
    }

    [Theory]
    [InlineData(200, 1, 0, 409)] // the button does not exist, but the request is fine
    [InlineData(201, 1, 0, 400)]
    [InlineData(1, 200, 0, 409)]
    [InlineData(1, 201, 0, 400)]
    [InlineData(1, 1, 64 * 1024, 409)]
    [InlineData(1, 1, 64 * 1024 + 1, 400)]
    [InlineData(1, 1, 1024 * 1024, 400)]
    public async Task A_body_has_limits(int requestId, int button, int size, int expected)
    {
        host.Open("1", true, "Yes");
        string body = new JsonObject { ["requestId"] = new string('r', requestId), ["button"] = new string('b', button) }.ToJsonString();
        (int status, JsonNode error) = await Post($"api/v3/dialogs/{session}-1/answer", body.PadRight(size));
        Assert.Equal(expected, status);
        if (expected == 400) Assert.Equal("request.invalid", (string?)error["code"]);
        // The connection is still good for the next one
        Assert.Equal(200, (await Answer("1", "Yes")).Status);
    }

    [Theory]
    [InlineData("GET", "answer")]
    [InlineData("PUT", "answer")]
    [InlineData("GET", "close")]
    [InlineData("DELETE", "close")]
    public async Task Only_POST_answers(string method, string command)
    {
        host.Open("1", true, "Yes");
        using HttpResponseMessage response = await http.SendAsync(
            new HttpRequestMessage(new HttpMethod(method), $"api/v3/dialogs/{session}-1/{command}?button=Yes&requestId=a"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(["POST"], response.Content.Headers.Allow);
        Assert.Empty(host.Pressed);
    }

    [Fact]
    public async Task Dialogs_that_cannot_be_read_are_an_error_of_their_topic_only()
    {
        host.ReadFailure = new InvalidOperationException("driver gone");
        for (int i = 0; i < 250 && (await State())["topics"]!["dialogs"] is not JsonObject; i++) await Task.Delay(20);
        JsonNode topics = (await State())["topics"]!;
        ContractFixtures.AssertMatches("topics/dialogs.error.json", topics["dialogs"]!.ToJsonString());
        Assert.NotNull(topics["camera"]!["Connected"]);
    }
}
