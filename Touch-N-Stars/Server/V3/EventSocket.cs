using System;
using System.Threading.Tasks;
using EmbedIO.WebSockets;
using NINA.Core.Utility;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3;

/// <summary>
/// <c>/ws/events</c>: sends every client its events, each from its own task, so a slow or dead client delays neither
/// NINA nor the others. A client that falls too far behind is disconnected and has to start over.
/// </summary>
internal sealed class EventSocket : WebSocketModule
{
    private readonly LiveState state;

    public EventSocket(string urlPath, LiveState state) : base(urlPath, true)
    {
        this.state = state;
    }

    protected override Task OnClientConnectedAsync(IWebSocketContext context)
    {
        EventSubscription subscription = state.Subscribe();
        _ = Task.Run(() => ServeAsync(context, subscription));
        return Task.CompletedTask;
    }

    /// <summary>Clients only listen here.</summary>
    protected override Task OnMessageReceivedAsync(IWebSocketContext context, byte[] buffer, IWebSocketReceiveResult result)
        => Task.CompletedTask;

    /// <summary>
    /// Runs until the client is gone, which shows with the next message, at the latest the next heartbeat.
    /// </summary>
    private async Task ServeAsync(IWebSocketContext context, EventSubscription subscription)
    {
        using (subscription)
        {
            Task sending = SendAllAsync(context, subscription);
            // Not only the sending: with a full TCP buffer it hangs for as long as the connection exists.
            await Task.WhenAny(sending, subscription.Overflow).ConfigureAwait(false);
            if (subscription.Overflow.IsCompleted)
            {
                Logger.Warning($"v3: event client {context.RemoteEndPoint} is too slow and gets disconnected");
            }
        }

        await Abort(context).ConfigureAwait(false);
    }

    private static async Task Abort(IWebSocketContext context)
    {
        try
        {
            // Abnormal is the only code that closes the connection without sending a close frame first, which would
            // wait behind the same full buffer.
            await context.WebSocket.CloseAsync(CloseStatusCode.Abnormal).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Debug($"v3: closing event client {context.RemoteEndPoint} failed: {ex.Message}");
        }
    }

    private async Task SendAllAsync(IWebSocketContext context, EventSubscription subscription)
    {
        try
        {
            await foreach (string message in subscription.Messages.ReadAllAsync().ConfigureAwait(false))
            {
                // Not the module's SendAsync, which swallows errors
                await context.WebSocket.SendAsync(Encoding.GetBytes(message), true).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Logger.Debug($"v3: event client {context.RemoteEndPoint} is gone: {ex.Message}");
        }
    }
}
