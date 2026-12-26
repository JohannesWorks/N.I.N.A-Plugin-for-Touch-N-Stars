using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using EmbedIO;
using EmbedIO.WebSockets;
using WebSocketException = System.Net.WebSockets.WebSocketException;
using TouchNStars.Server.V3.Core;
using Xunit;
using Xunit.Abstractions;

namespace TouchNStars.Tests.V3;

/// <summary>
/// <c>/api/nina</c> and <c>/ws/nina</c> over real connections, against a ninaAPI that runs on the same web server as the
/// real one and answers what a test wants.
/// </summary>
[Collection(HostCollection.Name)]
public sealed class NinaApiTests : IDisposable
{
    private sealed record Seen(string Method, string Address, NameValueCollection Headers, byte[] Body);

    /// <summary>Answers every message with the same one, and does what some of them say.</summary>
    private sealed class EchoSocket(string path) : WebSocketModule(path, true)
    {
        public readonly ConcurrentQueue<IWebSocketContext> Disconnected = new();
        public int Clients => ActiveContexts.Count;

        protected override async Task OnMessageReceivedAsync(IWebSocketContext context, byte[] buffer, IWebSocketReceiveResult result)
        {
            string text = Encoding.GetString(buffer);
            if (text == "close") await context.WebSocket.CloseAsync(CloseStatusCode.PolicyViolation);
            else if (text == "flood") _ = Task.Run(() => Flood(context));
            else await context.WebSocket.SendAsync(buffer, result.MessageType == 1);
        }

        protected override Task OnClientConnectedAsync(IWebSocketContext context) => context.WebSocket.SendAsync(Encoding.GetBytes($"hello from {UrlOf(context)}"), true);

        protected override Task OnClientDisconnectedAsync(IWebSocketContext context)
        {
            Disconnected.Enqueue(context);
            return Task.CompletedTask;
        }

        public void SendToAll(string text) => _ = BroadcastAsync(text);

        private static string UrlOf(IWebSocketContext context) => context.RequestUri.AbsolutePath;

        private static async Task Flood(IWebSocketContext context)
        {
            var data = new byte[64 * 1024];
            for (int i = 0; i < 300 && context.WebSocket.State == WebSocketState.Open; i++) await context.WebSocket.SendAsync(data, false);
        }
    }

    private const string PngType = "image/png";
    private static readonly byte[] Image = RandomBytes(20 * 1024 * 1024);

    private readonly ITestOutputHelper output;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ConcurrentQueue<Seen> seen = new();
    private readonly EchoSocket socket = new("/v2/socket");
    private readonly EchoSocket tppa = new("/v2/tppa");
    private readonly int ninaPort = TestPort.Free();
    private readonly SingleAddressHost plugin;
    private WebServer? nina;
    private Func<IHttpContext, Task> answer = context => context.SendStringAsync("{}", MimeType.Json, Encoding.UTF8);
    private int? namedPort;

    public NinaApiTests(ITestOutputHelper output)
    {
        this.output = output;
        namedPort = ninaPort;
        plugin = new SingleAddressHost(InterfaceFake.Create<ISlewableMount>((_, _) => null), () => Task.FromResult(namedPort));
        nina = new WebServer(o => o.WithUrlPrefix($"http://127.0.0.1:{ninaPort}/").WithMode(HttpListenerMode.EmbedIO))
            .WithModule(socket)
            .WithModule(tppa)
            .WithAction("/", HttpVerbs.Any, async context =>
            {
                var body = new MemoryStream();
                if (context.Request.HasEntityBody) await context.Request.InputStream.CopyToAsync(body);
                seen.Enqueue(new Seen(context.Request.HttpMethod, context.Request.RawUrl, context.Request.Headers, body.ToArray()));
                await answer(context);
            });
        SingleAddressHost.Run(nina, lifetime.Token);
    }

    public void Dispose()
    {
        plugin.Dispose();
        lifetime.Cancel();
        nina?.Dispose();
    }

    private void StopNina()
    {
        nina!.Dispose();
        nina = null;
    }

    private static byte[] RandomBytes(int count)
    {
        var bytes = new byte[count];
        new Random(1).NextBytes(bytes);
        return bytes;
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 1000 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    private static async Task AssertError(HttpResponseMessage response, int status, string code)
    {
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(code, JsonNode.Parse(await response.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
    }

    // The forwarder

    [Theory]
    [InlineData("api/nina/equipment/camera/info", "/v2/api/equipment/camera/info")]
    [InlineData("api/nina/version", "/v2/api/version")]
    [InlineData("api/nina/a?b=1&c=x%20y%2Fz&d", "/v2/api/a?b=1&c=x%20y%2Fz&d")]
    [InlineData("api/nina/livestack/image/M%2031%2FRGB/%C3%9C?q=%C3%BC", "/v2/api/livestack/image/M%2031%2FRGB/%C3%9C?q=%C3%BC")]
    public async Task Path_and_query_arrive_as_they_were_sent(string address, string expected)
    {
        Assert.Equal("{}", await plugin.Http.GetStringAsync(address));
        Assert.Equal(expected, Assert.Single(seen).Address);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("PATCH")]
    public async Task Method_body_and_headers_arrive(string method)
    {
        byte[] body = method == "GET" ? [] : Encoding.UTF8.GetBytes("""{"name":"Übung"}""");
        var request = new HttpRequestMessage(new HttpMethod(method), "api/nina/sequence/load");
        if (body.Length > 0)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json; charset=utf-8");
        }
        request.Headers.Add("If-None-Match", "\"abc\"");
        request.Headers.Add("Range", "bytes=0-9");
        request.Headers.Add("X-Own", "1");
        (await plugin.Http.SendAsync(request)).EnsureSuccessStatusCode();

        Seen arrived = Assert.Single(seen);
        Assert.Equal(method, arrived.Method);
        Assert.Equal(body, arrived.Body);
        Assert.Equal("\"abc\"", arrived.Headers["If-None-Match"]);
        Assert.Equal("bytes=0-9", arrived.Headers["Range"]);
        Assert.Equal("1", arrived.Headers["X-Own"]);
        Assert.Equal($"127.0.0.1:{ninaPort}", arrived.Headers["Host"]);
        if (body.Length > 0) Assert.Equal("application/json; charset=utf-8", arrived.Headers["Content-Type"]);
    }

    [Theory]
    [InlineData(404, "application/json", """{"Response":"","Error":"Sequence is not initialized","StatusCode":404,"Success":false,"Type":"API"}""")]
    [InlineData(409, "application/json", """{"Error":"Sequence is running"}""")]
    [InlineData(500, "text/html; charset=utf-8", "<html><body>500 Internal Server Error</body></html>")]
    [InlineData(400, "text/plain", "no")]
    [InlineData(302, "text/plain", "")]
    [InlineData(204, "text/html", "")]
    public async Task Status_type_and_body_come_back(int status, string type, string body)
    {
        answer = async context =>
        {
            context.Response.StatusCode = status;
            context.Response.ContentEncoding = null!;
            context.Response.ContentType = type;
            if (status == 302) context.Response.Headers["Location"] = "http://example.invalid/elsewhere";
            if (body.Length > 0) await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
        };
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        HttpResponseMessage response = await client.GetAsync($"http://127.0.0.1:{plugin.Port}/api/nina/x");
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(type, response.Content.Headers.ContentType?.ToString());
        Assert.Equal(body, await response.Content.ReadAsStringAsync());
        if (status == 302) Assert.Equal("http://example.invalid/elsewhere", response.Headers.Location?.ToString());
        Assert.Single(seen);
    }

    [Fact]
    public async Task Headers_of_an_image_come_back_and_the_CORS_headers_only_once()
    {
        answer = async context =>
        {
            context.Response.Headers["Access-Control-Allow-Origin"] = "http://other";
            context.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
            context.Response.Headers["Cache-Control"] = "max-age=60";
            context.Response.Headers["ETag"] = "\"abc\"";
            context.Response.Headers["Content-Disposition"] = "attachment; filename=\"M 31.png\"";
            context.Response.Headers["Content-Range"] = "bytes 0-9/100";
            context.Response.Headers["Accept-Ranges"] = "bytes";
            context.Response.StatusCode = 206;
            context.Response.ContentEncoding = null!;
            context.Response.ContentType = PngType;
            context.Response.ContentLength64 = 10;
            await context.Response.OutputStream.WriteAsync(new byte[10]);
        };
        HttpResponseMessage response = await plugin.Http.GetAsync("api/nina/image/0");
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(["*"], response.Headers.GetValues("Access-Control-Allow-Origin"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Private-Network"));
        Assert.Equal("max-age=60", response.Headers.CacheControl?.ToString());
        Assert.Equal("\"abc\"", response.Headers.ETag?.ToString());
        Assert.Equal(["bytes"], response.Headers.AcceptRanges);
        Assert.Equal(PngType, response.Content.Headers.ContentType?.ToString());
        Assert.Equal(10, response.Content.Headers.ContentLength);
        Assert.Equal("attachment; filename=\"M 31.png\"", response.Content.Headers.ContentDisposition?.ToString());
        Assert.Equal("bytes 0-9/100", response.Content.Headers.ContentRange?.ToString());
    }

    [Fact]
    public async Task A_CORS_preflight_is_answered_by_the_plugin()
    {
        var request = new HttpRequestMessage(HttpMethod.Options, "api/nina/x");
        request.Headers.Add("Access-Control-Request-Method", "POST");
        HttpResponseMessage response = await plugin.Http.SendAsync(request);
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal(["*"], response.Headers.GetValues("Access-Control-Allow-Origin"));
        Assert.Empty(seen);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_large_image_is_passed_on_while_it_arrives(bool knownLength)
    {
        var halfWay = new TaskCompletionSource();
        answer = async context =>
        {
            context.Response.ContentEncoding = null!;
            context.Response.ContentType = PngType;
            if (knownLength) context.Response.ContentLength64 = Image.Length;
            else context.Response.SendChunked = true;
            await context.Response.OutputStream.WriteAsync(Image.AsMemory(0, Image.Length / 2));
            await halfWay.Task;
            await context.Response.OutputStream.WriteAsync(Image.AsMemory(Image.Length / 2));
        };
        using HttpResponseMessage response = await plugin.Http.GetAsync("api/nina/image/0", HttpCompletionOption.ResponseHeadersRead);
        Stream stream = await response.Content.ReadAsStreamAsync();
        var received = new byte[Image.Length];
        await stream.ReadExactlyAsync(received, 0, Image.Length / 2).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        halfWay.SetResult();
        await stream.ReadExactlyAsync(received, Image.Length / 2, Image.Length / 2);
        Assert.Equal(0, await stream.ReadAsync(new byte[1]));
        Assert.True(Image.AsSpan().SequenceEqual(received));
        Assert.Equal(knownLength ? Image.Length : null, response.Content.Headers.ContentLength);
    }

    [Fact]
    public async Task A_large_body_arrives()
    {
        (await plugin.Http.PostAsync("api/nina/upload", new ByteArrayContent(Image))).EnsureSuccessStatusCode();
        Assert.True(Image.AsSpan().SequenceEqual(Assert.Single(seen).Body));
    }

    [Fact]
    public async Task A_stop_gets_through_while_many_requests_wait()
    {
        var release = new TaskCompletionSource();
        answer = async context =>
        {
            if (context.Request.Url.AbsolutePath.EndsWith("slow")) await release.Task;
            await context.SendStringAsync("done", "text/plain", Encoding.UTF8);
        };
        Task<string>[] slow = Enumerable.Range(0, 40).Select(_ => plugin.Http.GetStringAsync("api/nina/slow")).ToArray();
        await Until(() => seen.Count == slow.Length);
        var watch = Stopwatch.StartNew();
        Assert.Equal("done", await plugin.Http.GetStringAsync("api/nina/stop"));
        output.WriteLine($"Stop behind {slow.Length} open requests: {watch.ElapsedMilliseconds} ms");
        Assert.InRange(watch.ElapsedMilliseconds, 0, 1000);
        Assert.All(slow, task => Assert.False(task.IsCompleted));
        release.SetResult();
        Assert.All(await Task.WhenAll(slow), text => Assert.Equal("done", text));
    }

    [Fact]
    public async Task A_client_that_goes_away_does_not_end_the_command()
    {
        var gone = new TaskCompletionSource();
        var carriedOut = new TaskCompletionSource();
        answer = async context =>
        {
            await gone.Task;
            await Task.Delay(300);
            if (context.CancellationToken.IsCancellationRequested) carriedOut.SetCanceled();
            else carriedOut.SetResult();
        };
        using (var cancel = new CancellationTokenSource())
        {
            Task request = plugin.Http.GetAsync("api/nina/equipment/mount/slew", cancel.Token);
            await Until(() => seen.Count == 1);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        }
        gone.SetResult();
        await carriedOut.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(seen);
        answer = context => context.SendStringAsync("next", "text/plain", Encoding.UTF8);
        Assert.Equal("next", await plugin.Http.GetStringAsync("api/nina/next"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task Without_a_port_there_is_an_answer_at_once(int? port)
    {
        namedPort = port;
        await AssertError(await plugin.Http.GetAsync("api/nina/version"), 503, "ninaApi.notRunning");
        await AssertError(await plugin.Http.PostAsync("api/nina/x", new ByteArrayContent(Image)), 503, "ninaApi.notRunning");
        Assert.Empty(seen);
    }

    [Fact]
    public async Task A_ninaAPI_that_is_not_running_shows_at_once_and_is_found_again_on_another_port()
    {
        StopNina();
        var watch = Stopwatch.StartNew();
        await AssertError(await plugin.Http.GetAsync("api/nina/version"), 503, "ninaApi.notRunning");
        output.WriteLine($"503 after {watch.ElapsedMilliseconds} ms");
        Assert.InRange(watch.ElapsedMilliseconds, 0, 1000);

        int other = TestPort.Free();
        using var again = new WebServer(o => o.WithUrlPrefix($"http://127.0.0.1:{other}/").WithMode(HttpListenerMode.EmbedIO))
            .WithAction("/", HttpVerbs.Any, context => context.SendStringAsync("back", "text/plain", Encoding.UTF8));
        SingleAddressHost.Run(again, lifetime.Token);
        namedPort = other;
        Assert.Equal("back", await plugin.Http.GetStringAsync("api/nina/version"));
    }

    /// <summary>.NET repeats such a request by itself, which would move the mount four times.</summary>
    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task A_request_without_an_answer_is_not_repeated(string method)
    {
        using var raw = new RawServer(stream => { stream.Close(); return Task.CompletedTask; });
        namedPort = raw.Port;
        HttpResponseMessage response = await plugin.Http.SendAsync(new HttpRequestMessage(new HttpMethod(method), "api/nina/equipment/mount/slew"));
        await AssertError(response, 502, "ninaApi.noAnswer");
        await Task.Delay(300);
        Assert.Equal(1, raw.Requests);
    }

    [Fact]
    public async Task An_answer_that_ends_too_early_does_not_look_complete()
    {
        using var raw = new RawServer(async stream =>
        {
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: 100000\r\n\r\n12345"u8.ToArray());
            stream.Close();
        });
        namedPort = raw.Port;
        await Assert.ThrowsAsync<HttpRequestException>(() => plugin.Http.GetByteArrayAsync("api/nina/image/0").WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData("/api/nina/../x")]
    [InlineData("/api/nina/%2e%2e/x")]
    [InlineData("/api/nina/..%2f..%2fx")]
    [InlineData("/api/nina/..%5c..%5cx")]
    [InlineData("/api/nina/..\\..\\x")]
    [InlineData("/api/nina/%2e%2e%2f%2e%2e%2fx")]
    [InlineData("/api/nina//example.invalid/x")]
    [InlineData("/api/nina/@example.invalid/x")]
    [InlineData("/api/nina/http://example.invalid/x")]
    [InlineData("/api/nina/a/../../../x")]
    [InlineData("/api/nina/./../../x")]
    [InlineData("/api/nina/;/../../x")]
    [InlineData("http://example.invalid/api/nina/x")]
    [InlineData("/api/nina")]
    [InlineData("/api/nina/")]
    public async Task No_path_leads_out_of_the_ninaAPI(string path)
    {
        string head = await SendRaw(path);
        output.WriteLine($"{path} -> {head} -> {string.Join(", ", seen.Select(s => s.Address))}");
        // The ninaAPI resolves the dots before it looks for a route, but does not take an encoded slash for one
        Assert.All(seen, request => Assert.StartsWith("/v2/api/", new Uri($"http://x{request.Address}").AbsolutePath));
        Assert.All(seen, request => Assert.Equal($"127.0.0.1:{ninaPort}", request.Headers["Host"]));
        Assert.StartsWith("HTTP/1.1 ", head);
    }

    [Theory]
    [InlineData("api/ninax/version")]
    [InlineData("api/version")]
    public async Task Other_addresses_stay_with_the_plugin(string address)
    {
        Assert.Equal("old", await plugin.Http.GetStringAsync(address));
        Assert.Empty(seen);
    }

    /// <summary>Sends a request line that HttpClient would clean up, and returns the status line.</summary>
    private async Task<string> SendRaw(string path)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, plugin.Port);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:{plugin.Port}\r\nConnection: close\r\n\r\n"));
        using var reader = new StreamReader(stream);
        return await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) ?? "";
    }

    [Fact]
    public async Task Extra_time()
    {
        byte[] small = Encoding.UTF8.GetBytes(new string('x', 2000));
        answer = async context =>
        {
            byte[] body = context.Request.Url.AbsolutePath.EndsWith("image") ? Image : small;
            context.Response.ContentLength64 = body.Length;
            await context.Response.OutputStream.WriteAsync(body);
        };
        string direct = $"http://127.0.0.1:{ninaPort}/v2/api/";
        foreach ((string name, int count) in new[] { ("small", 300), ("image", 10) })
        {
            double[] medians = new double[2];
            string[] bases = [direct, "api/nina/"];
            for (int which = 0; which < 2; which++)
            {
                for (int i = 0; i < 10 && name == "small"; i++) await plugin.Http.GetByteArrayAsync(bases[which] + name);
                var times = new List<double>();
                for (int i = 0; i < count; i++)
                {
                    long start = Stopwatch.GetTimestamp();
                    await plugin.Http.GetByteArrayAsync(bases[which] + name);
                    times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
                times.Sort();
                medians[which] = times[count / 2];
                output.WriteLine($"{name} {(which == 0 ? "direct" : "through the plugin")}: median {times[count / 2]:F2} ms, 95 % {times[count * 95 / 100]:F2} ms");
            }
            // Only a guard against something absurd, the numbers are for reading
            Assert.InRange(medians[1] - medians[0], -1000, 1000);
        }
    }

    // The relays

    [Theory]
    [InlineData("socket")]
    [InlineData("tppa")]
    public async Task Messages_go_both_ways_unchanged(string name)
    {
        using ClientWebSocket client = await plugin.Connect($"/ws/nina/{name}");
        Assert.Equal($"hello from /v2/{name}", await client.ReceiveText());
        await client.SendText("""{"Action":"start-alignment","Name":"Ü"}""");
        Assert.Equal("""{"Action":"start-alignment","Name":"Ü"}""", await client.ReceiveText());

        byte[] large = Image[..(3 * 1024 * 1024)];
        await client.SendAsync(large, WebSocketMessageType.Binary, true, CancellationToken.None);
        (WebSocketMessageType type, byte[]? data) = await client.ReceiveMessage();
        Assert.Equal(WebSocketMessageType.Binary, type);
        Assert.True(large.AsSpan().SequenceEqual(data));
    }

    [Fact]
    public async Task Every_client_has_its_own_connection()
    {
        ClientWebSocket[] clients = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => plugin.Connect("/ws/nina/socket")));
        await Until(() => socket.Clients == 5);
        await Task.WhenAll(clients.Select(async (client, i) =>
        {
            await client.ReceiveText();
            await client.SendText($"{i}");
            Assert.Equal($"{i}", await client.ReceiveText());
        }));
        socket.SendToAll("for all");
        foreach (ClientWebSocket client in clients) Assert.Equal("for all", await client.ReceiveText());
        clients[0].Abort();
        await Until(() => socket.Clients == 4);
        await clients[1].SendText("still here");
        Assert.Equal("still here", await clients[1].ReceiveText());
        foreach (ClientWebSocket client in clients) client.Dispose();
        await Until(() => socket.Clients == 0);
    }

    [Fact]
    public async Task A_client_that_closes_closes_the_ninaAPI_side()
    {
        using ClientWebSocket client = await plugin.Connect("/ws/nina/tppa");
        await client.ReceiveText();
        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, null, new CancellationTokenSource(5000).Token);
        await Until(() => tppa.Disconnected.Count == 1);
    }

    [Fact]
    public async Task The_code_of_the_ninaAPI_reaches_the_client_after_its_last_message()
    {
        using ClientWebSocket client = await plugin.Connect("/ws/nina/socket");
        await client.ReceiveText();
        await client.SendText("last");
        await client.SendText("close");
        Assert.Equal("last", await client.ReceiveText());
        Assert.Null(await client.ReceiveText());
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, client.CloseStatus);
    }

    [Fact]
    public async Task A_ninaAPI_that_vanishes_closes_with_going_away()
    {
        using var raw = new RawServer(async (stream, head) =>
        {
            string key = head.Split("Sec-WebSocket-Key: ")[1].Split("\r\n")[0];
            string accept = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
            await Task.Delay(200);
            stream.Close();
        });
        namedPort = raw.Port;
        using ClientWebSocket client = await plugin.Connect("/ws/nina/socket");
        Assert.Null(await client.ReceiveText());
        Assert.Equal(WebSocketCloseStatus.EndpointUnavailable, client.CloseStatus);
    }

    [Fact]
    public async Task A_client_that_does_not_read_is_disconnected_and_harms_nobody()
    {
        using ClientWebSocket lazy = await plugin.Connect("/ws/nina/socket");
        using ClientWebSocket good = await plugin.Connect("/ws/nina/socket");
        await good.ReceiveText();
        await lazy.ReceiveText();
        await lazy.SendText("flood");
        await Task.Delay(2000);
        // What was on its way, and then nothing instead of the whole 19 MB
        long received = 0;
        await Assert.ThrowsAsync<WebSocketException>(async () =>
        {
            while (true) received += (await lazy.ReceiveMessage()).Data!.Length;
        });
        output.WriteLine($"Received: {received / 1024} KB");
        Assert.InRange(received, 0, 15 * 1024 * 1024);
        await good.SendText("alive");
        Assert.Equal("alive", await good.ReceiveText());
    }

    [Fact]
    public async Task Without_the_ninaAPI_the_handshake_fails_at_once()
    {
        StopNina();
        await AssertHandshake("socket", 503, "ninaApi.notRunning");
        namedPort = null;
        await AssertHandshake("tppa", 503, "ninaApi.notRunning");
        var socketOfClient = new ClientWebSocket();
        await Assert.ThrowsAsync<WebSocketException>(() => socketOfClient.ConnectAsync(new Uri($"ws://127.0.0.1:{plugin.Port}/ws/nina/socket"), CancellationToken.None));
    }

    [Theory]
    [InlineData("mount")]
    [InlineData("filterwheel")]
    [InlineData("")]
    [InlineData("socket/x")]
    public async Task Only_the_listed_sockets_exist(string name)
    {
        using var request = Handshake($"ws/nina/{name}");
        HttpResponseMessage response = await plugin.Http.SendAsync(request);
        Assert.Contains((int)response.StatusCode, new[] { 400, 404 });
        Assert.Equal(0, socket.Clients + tppa.Clients);
    }

    [Fact]
    public async Task A_plain_request_to_a_socket_is_an_error()
    {
        await AssertError(await plugin.Http.GetAsync("ws/nina/socket"), 400, "request.invalid");
        await AssertError(await plugin.Http.PostAsync("ws/nina/socket", null), 405, "request.methodNotAllowed");
        Assert.Equal(0, socket.Clients);
    }

    private async Task AssertHandshake(string name, int status, string code)
    {
        using var request = Handshake($"ws/nina/{name}");
        var watch = Stopwatch.StartNew();
        await AssertError(await plugin.Http.SendAsync(request), status, code);
        Assert.InRange(watch.ElapsedMilliseconds, 0, 1000);
    }

    private static HttpRequestMessage Handshake(string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Connection.Add("Upgrade");
        request.Headers.Upgrade.Add(new ProductHeaderValue("websocket"));
        request.Headers.Add("Sec-WebSocket-Version", "13");
        request.Headers.Add("Sec-WebSocket-Key", "dGhlIHNhbXBsZSBub25jZQ==");
        return request;
    }

    /// <summary>Reads the head of a request and then does what no web server would let a test do.</summary>
    private sealed class RawServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private int requests;

        public RawServer(Func<NetworkStream, Task> handle) : this((stream, _) => handle(stream)) { }

        public RawServer(Func<NetworkStream, string, Task> handle)
        {
            listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client = await listener.AcceptTcpClientAsync();
                    NetworkStream stream = client.GetStream();
                    var head = new StringBuilder();
                    var buffer = new byte[4096];
                    while (!head.ToString().Contains("\r\n\r\n"))
                    {
                        int count = await stream.ReadAsync(buffer);
                        if (count == 0) break;
                        head.Append(Encoding.ASCII.GetString(buffer, 0, count));
                    }
                    Interlocked.Increment(ref requests);
                    await handle(stream, head.ToString());
                }
            });
        }

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public int Requests => requests;
        public void Dispose() => listener.Stop();
    }
}
