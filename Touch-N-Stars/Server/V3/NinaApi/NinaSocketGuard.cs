using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.WebSockets;
using WebSocketException = System.Net.WebSockets.WebSocketException;

namespace TouchNStars.Server.V3.NinaApi;

/// <summary>
/// Opens the socket of the ninaAPI before a client's handshake is answered. So the client sees a failed handshake when
/// the ninaAPI is not there, as if it had asked it directly, and nothing it sends at once gets lost.
/// Has to come before the <see cref="NinaSocketRelay"/>s.
/// </summary>
internal sealed class NinaSocketGuard : WebModuleBase
{
    /// <summary>The sockets of the ninaAPI that can be reached. Not "mount": manual slewing has its own, safer one.</summary>
    public static readonly string[] Names = ["socket", "tppa"];

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly object OpenedKey = new();

    private readonly NinaApiLink link;

    public NinaSocketGuard(string baseRoute, NinaApiLink link) : base(baseRoute)
    {
        this.link = link;
        this.HandleHttpException(V3Http.HandleHttpException).HandleUnhandledException(V3Http.HandleException);
    }

    public override bool IsFinalHandler => false;

    /// <summary>Hands the opened socket over to the relay, which has to close it from then on.</summary>
    public static ClientWebSocket Take(IWebSocketContext context) => Take(context.Items);

    private static ClientWebSocket Take(IDictionary<object, object> items)
    {
        if (!items.TryGetValue(OpenedKey, out object opened)) return null;
        items.Remove(OpenedKey);
        return (ClientWebSocket)opened;
    }

    protected override async Task OnRequestAsync(IHttpContext context)
    {
        string name = context.RequestedPath.TrimStart('/');
        if (!Names.Contains(name)) throw HttpException.NotFound();
        EventSocketGuard.CheckHandshake(context);
        // Without a handshake the relay's module answers with an error itself
        if (!context.Request.IsWebSocketRequest) return;

        if (await link.FindPort().ConfigureAwait(false) is not { } port)
        {
            await V3Http.SendError(context, 503, NinaApiLink.NotRunning, "The Advanced API is not installed or its web server is off").ConfigureAwait(false);
            return;
        }

        var socket = new ClientWebSocket();
        try
        {
            using HttpMessageInvoker connection = NinaApiLink.ForOneRequest();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            limit.CancelAfter(ConnectTimeout);
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/v2/{name}"), connection, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            socket.Dispose();
            await V3Http.SendError(context, 503, NinaApiLink.NotRunning, $"The Advanced API does not open /v2/{name} on port {port}: {ex.Message}").ConfigureAwait(false);
            return;
        }

        context.Items[OpenedKey] = socket;
        // If the handshake fails after all, no relay has taken it
        context.OnClose(closed => Take(closed.Items)?.Dispose());
    }
}
