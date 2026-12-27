using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using EmbedIO;
using EmbedIO.WebApi;
using EmbedIO.Routing;
using TouchNStars.Server;
using TouchNStars.Server.V3;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using TouchNStars.Server.V3.Platform;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>The contract over HTTP and WebSocket, with the header module and an old "/api" module as in the plugin.</summary>
[Collection(HostCollection.Name)]
public sealed class V3ServerTests : IAsyncLifetime
{
    public sealed class OldController : WebApiController
    {
        [Route(HttpVerbs.Get, "/old")]
        public string Old() => "still here";

        public int Caught;

        /// <summary>Matches v3 addresses too, as "/v3/info" below "/api".</summary>
        [Route(HttpVerbs.Post, "/{area}/{action}")]
        public string CatchAll(string area, string action)
        {
            Interlocked.Increment(ref Caught);
            return "carried out";
        }
    }

    public sealed class BrokenController : WebApiController
    {
        [Route(HttpVerbs.Get, "/fail")]
        public string Fail() => throw new InvalidOperationException("driver gone");
    }

    /// <summary>Dialogs, jobs, sequence, autofocus, flats, images, profile, USB drives and three of other plugins, and on PINS messages and progress as well.</summary>
    private static readonly int ApplicationTopics = ContractFixtures.Platform == "pins" ? 13 : 11;

    private readonly CancellationTokenSource lifetime = new();
    private readonly int port = TestPort.Free();
    private readonly FakeRig rig = new();
    private readonly HttpClient http = new();
    private readonly OldController old = new();
    private V3Server v3 = null!;
    private WebServer server = null!;

    public async Task InitializeAsync()
    {
        http.BaseAddress = new Uri($"http://127.0.0.1:{port}/");
        server = new WebServer(o => o.WithUrlPrefix($"http://127.0.0.1:{port}/").WithMode(HttpListenerMode.EmbedIO))
            .WithModule(new CustomHeaderModule());
        v3 = new V3Server(rig.Mediators, autofocusReports: "no such folder", usbDrives: new FakeUsbDrives());
        server = v3.AddModules(server)
            .WithWebApi("/api", m => m.WithController(() => old))
            .WithWebApi("/broken", m => m.WithController<BrokenController>().HandleUnhandledException(V3Http.HandleException));
        _ = server.RunAsync(lifetime.Token);
        while (server.State != WebServerState.Listening) await Task.Delay(10);
        v3.Start();
        await Until(async () => (await State())["topics"]!.AsObject().Count == rig.Devices.Count + ApplicationTopics);
    }

    public Task DisposeAsync()
    {
        v3.Dispose();
        lifetime.Cancel();
        server.Dispose();
        http.Dispose();
        return Task.CompletedTask;
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        for (int i = 0; i < 500; i++)
        {
            if (await condition()) return;
            await Task.Delay(20);
        }
        Assert.Fail("Timed out");
    }

    private async Task<JsonNode> State() => JsonNode.Parse(await http.GetStringAsync("api/v3/state"))!;

    private async Task<ClientWebSocket> Connect()
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/events"), CancellationToken.None);
        return socket;
    }

    private static async Task<JsonNode?> Receive(ClientWebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var buffer = new byte[65536];
        int length = 0;
        while (true)
        {
            WebSocketReceiveResult part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), timeout.Token);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            length += part.Count;
            if (part.EndOfMessage) return JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, length));
        }
    }

    [Fact]
    public async Task Info_matches_the_fixture()
    {
        using HttpResponseMessage response = await http.GetAsync("api/v3/info");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        JsonNode info = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        // The versions change with every release
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", (string)info["pluginVersion"]!);
        info["pluginVersion"] = "1.6.4.0";
        Assert.Matches(@"^\d+\.\d+", (string)info["host"]!["version"]!);
        info["host"]!["version"] = "3.3.0.1073";
        ContractFixtures.AssertMatches($"info.{ContractFixtures.Platform}.json", info.ToJsonString());
    }

    [Fact]
    public async Task State_and_changed_event_match_the_fixtures()
    {
        JsonNode state = await State();
        Assert.Matches("^[0-9a-f]{12}$", (string)state["session"]!);
        string session = (string)state["session"]!;
        state["session"] = "b1f0c2d4e6a8";
        ContractFixtures.AssertMatches($"state.{ContractFixtures.Platform}.json", state.ToJsonString());

        using ClientWebSocket socket = await Connect();
        JsonNode hello = (await Receive(socket))!;
        Assert.Equal("heartbeat", (string?)hello["type"]);
        Assert.Equal(rig.Devices.Count + ApplicationTopics, (long)hello["seq"]!);
        Assert.Equal(session, (string?)hello["session"]);

        rig.Camera.Info.Temperature = -10;
        rig.Camera.Broadcast();
        JsonNode changed;
        do changed = (await Receive(socket))!; while ((string?)changed["type"] == "heartbeat");
        changed["session"] = "b1f0c2d4e6a8";
        ContractFixtures.AssertMatches($"events/camera.changed.{ContractFixtures.Platform}.json", changed.ToJsonString());
    }

    [Theory]
    [InlineData("GET", "api/v3/nothing", 404, "request.unknownAddress")]
    [InlineData("GET", "api/v3", 404, "request.unknownAddress")]
    [InlineData("POST", "api/v3/nothing", 404, "request.unknownAddress")]
    [InlineData("GET", "ws/events", 400, "request.invalid")]
    [InlineData("GET", "ws/events/foo", 404, "request.unknownAddress")]
    public async Task Errors_have_a_real_status_and_a_code(string method, string path, int status, string code)
    {
        using HttpResponseMessage response = await http.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        string body = await response.Content.ReadAsStringAsync();
        Assert.Equal(status, (int)response.StatusCode);
        JsonNode error = JsonNode.Parse(body)!;
        Assert.Equal(code, (string?)error["code"]);
        Assert.Equal(["code", "message"], error.AsObject().Select(f => f.Key));
        Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Theory]
    [InlineData("POST", "api/v3/info")]
    [InlineData("PUT", "api/v3/info")]
    [InlineData("POST", "api/v3/state")]
    [InlineData("DELETE", "api/v3/state")]
    [InlineData("POST", "ws/events")]
    public async Task A_wrong_method_is_told_the_allowed_ones(string method, string path)
    {
        using HttpResponseMessage response = await http.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(["GET"], response.Content.Headers.Allow);
        JsonNode error = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("request.methodNotAllowed", (string?)error["code"]);
        Assert.Equal(["code", "message"], error.AsObject().Select(f => f.Key));
        Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Theory]
    [InlineData("api/v3/info", 200)]
    [InlineData("api/v3/state", 200)]
    [InlineData("api/v3/nothing", 404)]
    [InlineData("ws/events", 400)]
    [InlineData("ws/events/foo", 404)]
    [InlineData("broken/fail", 500)]
    public async Task No_answer_may_be_cached(string path, int status)
    {
        using HttpResponseMessage response = await http.GetAsync(path);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
    }

    [Theory]
    [InlineData("ws/events", "tns.v3", 400, "request.invalid")]
    [InlineData("ws/events/foo", null, 404, "request.unknownAddress")]
    public async Task A_rejected_WebSocket_handshake_has_a_code_too(string path, string? subprotocol, int status, string code)
    {
        var handshake = new HttpRequestMessage(HttpMethod.Get, path);
        handshake.Headers.Add("Connection", "Upgrade");
        handshake.Headers.Add("Upgrade", "websocket");
        handshake.Headers.Add("Sec-WebSocket-Key", "dGhlIHNhbXBsZSBub25jZQ==");
        handshake.Headers.Add("Sec-WebSocket-Version", "13");
        if (subprotocol != null) handshake.Headers.Add("Sec-WebSocket-Protocol", subprotocol);
        using HttpResponseMessage response = await http.SendAsync(handshake);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(code, (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["code"]);
    }

    [Theory]
    [InlineData("GET", "api/v3/nothing", "request.unknownAddress")]
    [InlineData("POST", "api/v3/state", "request.methodNotAllowed")]
    [InlineData("GET", "ws/events", "request.invalid")]
    [InlineData("GET", "broken/fail", "server.unexpected")]
    public async Task Errors_match_the_fixtures(string method, string path, string fixture)
    {
        using HttpResponseMessage response = await http.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
        ContractFixtures.AssertMatches($"errors/{fixture}.json", await response.Content.ReadAsStringAsync());
        if (path == "broken/fail") Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [Theory]
    [InlineData("api/v3/info")]
    [InlineData("api/v3/state")]
    public async Task Other_origins_may_read_it(string path)
    {
        using HttpResponseMessage get = await http.GetAsync(path);
        Assert.Equal("*", get.Headers.GetValues("Access-Control-Allow-Origin").Single());

        var preflight = new HttpRequestMessage(HttpMethod.Options, path);
        preflight.Headers.Add("Origin", "http://localhost:5173");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        using HttpResponseMessage response = await http.SendAsync(preflight);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("GET", response.Headers.GetValues("Access-Control-Allow-Methods").Single());
    }

    [Fact]
    public async Task A_rejected_request_does_not_reach_the_old_endpoints()
    {
        using HttpResponseMessage response = await http.PostAsync("api/v3/info", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        await Task.Delay(300); // the next module would run after the answer
        Assert.Equal(0, old.Caught);

        // The endpoint itself works, so the 0 above means something.
        Assert.Contains("carried out", await (await http.PostAsync("api/any/thing", new StringContent("{}"))).Content.ReadAsStringAsync());
        Assert.Equal(1, old.Caught);
    }

    [Fact]
    public async Task A_handshake_rejected_with_an_error_is_not_accepted_afterwards()
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
            $"POST /ws/events HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\nContent-Length: 0\r\n\r\n"));

        var answer = new StringBuilder();
        var buffer = new byte[10_000];
        using var end = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        try
        {
            for (int read; (read = await client.GetStream().ReadAsync(buffer, end.Token)) > 0;)
            {
                answer.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // Nothing more comes
        }
        Assert.StartsWith("HTTP/1.1 405", answer.ToString());
        Assert.DoesNotContain("101 Switching Protocols", answer.ToString());
    }

    [Fact]
    public async Task Old_endpoints_are_still_reached()
        => Assert.Contains("still here", await http.GetStringAsync("api/old"));

    [Fact]
    public async Task A_stopped_plugin_closes_the_socket_and_lets_go_of_the_devices()
    {
        using ClientWebSocket socket = await Connect();
        await Receive(socket);
        v3.Dispose();
        await Assert.ThrowsAnyAsync<WebSocketException>(async () => { while (await Receive(socket) != null) { } });
        Assert.All(rig.Devices.Values, device => Assert.Equal(0, device.ConsumerCount));
        Assert.Equal(0, rig.Images.Subscribers);
    }
}

/// <summary>A client that keeps its connection but stops reading, on real sockets.</summary>
public sealed class SlowClientTests : IDisposable
{
    // Far more than the TCP buffers of a connection hold
    private const int Events = 400;
    private static readonly string Filler = new('x', 100_000);

    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
    private readonly TcpClient slow = new() { ReceiveBufferSize = 4096 };
    private readonly ClientWebSocket fast = new();
    private readonly byte[] buffer = new byte[300_000];

    public void Dispose()
    {
        slow.Dispose();
        fast.Dispose();
        timeout.Dispose();
    }

    private async Task<WebServer> Connect(LiveState state)
    {
        int port = TestPort.Free();
        WebServer server = new WebServer(o => o.WithUrlPrefix($"http://127.0.0.1:{port}/").WithMode(HttpListenerMode.EmbedIO))
            .WithModule(new EventSocket("/ws/events", state));
        _ = server.RunAsync(timeout.Token);
        while (server.State != WebServerState.Listening) await Task.Delay(10);

        await slow.ConnectAsync(IPAddress.Loopback, port);
        await slow.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
            $"GET /ws/events HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n"));
        // Its handshake is answered, so it does take part.
        Assert.Equal((int)'H', slow.GetStream().ReadByte());

        await fast.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/events"), CancellationToken.None);
        await Next(); // the first heartbeat: the client is subscribed
        return server;
    }

    private async Task<JsonNode> Next()
    {
        int length = 0;
        while (true)
        {
            WebSocketReceiveResult part = await fast.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), timeout.Token);
            length += part.Count;
            if (part.EndOfMessage) return JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, length))!;
        }
    }

    private async Task SendEventsThatTheFastClientReads(LiveState state)
    {
        for (int i = 1; i <= Events; i++)
        {
            state.Raise("images", "saved", new { i, Filler });
            JsonNode message;
            do message = await Next(); while ((string?)message["type"] == "heartbeat");
            Assert.Equal(i, (long)message["seq"]!);
        }
    }

    /// <summary>Whether the server closes the connection although the client never reads: then writing fails.</summary>
    private async Task<bool> IsClosedByTheServer(TimeSpan within)
    {
        byte[] emptyTextFrame = [0x81, 0x80, 1, 2, 3, 4];
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < within; await Task.Delay(50))
        {
            try
            {
                await slow.GetStream().WriteAsync(emptyTextFrame, timeout.Token);
            }
            catch (IOException)
            {
                return true;
            }
        }
        return false;
    }

    [Fact]
    public async Task A_client_that_does_not_read_is_disconnected_and_the_others_get_everything()
    {
        using var state = new LiveState(V3Platform.Capabilities, clientQueueSize: 20);
        using WebServer server = await Connect(state);
        Assert.False(await IsClosedByTheServer(TimeSpan.FromMilliseconds(300)));
        await SendEventsThatTheFastClientReads(state);
        Assert.True(await IsClosedByTheServer(TimeSpan.FromSeconds(10)), "the slow client was never disconnected");
    }

    [Fact]
    public async Task The_server_stops_although_a_client_does_not_read()
    {
        // The queue never fills up, so the client is still connected when the server stops.
        using var state = new LiveState(V3Platform.Capabilities, clientQueueSize: 10_000);
        WebServer server = await Connect(state);
        await SendEventsThatTheFastClientReads(state);
        Assert.False(await IsClosedByTheServer(TimeSpan.FromMilliseconds(300)));

        Task stop = Task.Run(server.Dispose);
        Assert.Same(stop, await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(10))));
        await stop;
        Assert.True(await IsClosedByTheServer(TimeSpan.FromSeconds(10)), "the connection is still open");
    }
}
