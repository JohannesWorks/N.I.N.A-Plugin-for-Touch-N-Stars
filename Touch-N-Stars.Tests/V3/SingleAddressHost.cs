using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using EmbedIO;
using TouchNStars.Server;
using TouchNStars.Server.V3;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Tests.V3;

/// <summary>The plugin's web server with its header module and an old "/api", as far as the single address needs it.</summary>
internal sealed class SingleAddressHost : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly WebServer server;
    private readonly SingleAddress singleAddress;

    public SingleAddressHost(ISlewableMount mount, Func<Task<int?>> askNinaApiPort)
    {
        // EmbedIO blocks pool threads; on a busy computer the pool grows too slowly for the times the tests expect
        ThreadPool.GetMinThreads(out int workers, out int ports);
        ThreadPool.SetMinThreads(Math.Max(workers, 32), ports);
        Port = TestPort.Free();
        Http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{Port}/") };
        singleAddress = new SingleAddress(mount, askNinaApiPort);
        server = new WebServer(o => o.WithUrlPrefix($"http://127.0.0.1:{Port}/").WithMode(HttpListenerMode.EmbedIO))
            .WithModule(new CustomHeaderModule());
        server = singleAddress.AddModules(server)
            .WithAction("/api", HttpVerbs.Any, context => context.SendStringAsync("old", "text/plain", Encoding.UTF8));
        Run(server, lifetime.Token);
    }

    public int Port { get; }
    public HttpClient Http { get; }

    public static void Run(WebServer server, CancellationToken lifetime)
    {
        _ = server.RunAsync(lifetime);
        while (server.State != WebServerState.Listening) Thread.Sleep(5);
    }

    public async Task<ClientWebSocket> Connect(string path)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{Port}{path}"), CancellationToken.None);
        return socket;
    }

    /// <summary>As the plugin does when it stops: the mount first.</summary>
    public void StopSlewing() => singleAddress.Dispose();

    public void Dispose()
    {
        singleAddress.Dispose();
        lifetime.Cancel();
        server.Dispose();
        Http.Dispose();
    }
}

internal static class SocketExtensions
{
    public static Task SendText(this WebSocket socket, string text) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>One whole message; the data is null for a close.</summary>
    public static async Task<(WebSocketMessageType Type, byte[]? Data)> ReceiveMessage(this WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var buffer = new byte[64 * 1024];
        using var data = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
            if (part.MessageType == WebSocketMessageType.Close) return (part.MessageType, null);
            data.Write(buffer, 0, part.Count);
            if (part.EndOfMessage) return (part.MessageType, data.ToArray());
        }
    }

    public static async Task<string?> ReceiveText(this WebSocket socket) =>
        (await socket.ReceiveMessage()).Data is { } data ? Encoding.UTF8.GetString(data) : null;

    public static async Task<JsonNode> ReceiveJson(this WebSocket socket) => JsonNode.Parse((await socket.ReceiveText())!)!;
}
