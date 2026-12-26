using System;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using EmbedIO.WebSockets;
using NINA.Core.Utility;
using WebSocketException = System.Net.WebSockets.WebSocketException;

namespace TouchNStars.Server.V3.NinaApi;

/// <summary>
/// One socket of the ninaAPI, passed on unchanged. Every client has its own connection to the ninaAPI, opened by the
/// <see cref="NinaSocketGuard"/>, and when one side ends, so does the other.
/// </summary>
internal sealed class NinaSocketRelay(string urlPath) : WebSocketModule(urlPath, true)
{
    /// <summary>What may wait for a side that does not read. The ninaAPI must not be held up: it may wait for its clients.</summary>
    internal const int MaximumWaiting = 4 * 1024 * 1024;

    private static readonly object RelayKey = new();

    protected override Task OnClientConnectedAsync(IWebSocketContext context)
    {
        var relay = new Relay(context, NinaSocketGuard.Take(context));
        context.Items[RelayKey] = relay;
        _ = Task.Run(relay.RunAsync);
        return Task.CompletedTask;
    }

    // Without waiting for anything: EmbedIO goes on with the next message at the first await
    protected override Task OnMessageReceivedAsync(IWebSocketContext context, byte[] buffer, IWebSocketReceiveResult result)
    {
        ((Relay)context.Items[RelayKey]).FromClient(new Message(buffer, result.MessageType == (int)Opcode.Text));
        return Task.CompletedTask;
    }

    protected override Task OnClientDisconnectedAsync(IWebSocketContext context)
    {
        ((Relay)context.Items[RelayKey]).ClientIsGone();
        return Task.CompletedTask;
    }

    private readonly record struct Message(byte[] Data, bool IsText);

    /// <summary>Messages on their way to one side, limited by their size.</summary>
    private sealed class Queue
    {
        private readonly Channel<Message> messages = Channel.CreateUnbounded<Message>();
        private long waiting;

        /// <summary>False when the receiver is too far behind.</summary>
        public bool Add(Message message)
        {
            if (Interlocked.Add(ref waiting, message.Data.Length) > MaximumWaiting) return false;
            messages.Writer.TryWrite(message);
            return true;
        }

        public void Complete() => messages.Writer.TryComplete();

        public async Task SendAllAsync(Func<Message, Task> send)
        {
            await foreach (Message message in messages.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                await send(message).ConfigureAwait(false);
                Interlocked.Add(ref waiting, -message.Data.Length);
            }
        }
    }

    private sealed class Relay(IWebSocketContext client, ClientWebSocket nina)
    {
        private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan LastMessagesTimeout = TimeSpan.FromSeconds(10);

        private readonly Queue toClient = new();
        private readonly Queue toNina = new();
        /// <summary>Set when the client is gone or gets disconnected without a close frame.</summary>
        private readonly TaskCompletionSource<string> lost = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void FromClient(Message message)
        {
            if (!toNina.Add(message)) lost.TrySetResult("sends faster than the Advanced API reads");
        }

        public void ClientIsGone() => lost.TrySetResult(null);

        public async Task RunAsync()
        {
            Task receiving = ReceiveAsync();
            Task sending = toClient.SendAllAsync(message => client.WebSocket.SendAsync(message.Data, message.IsText));
            Task forwarding = toNina.SendAllAsync(message => nina.SendAsync(message.Data,
                message.IsText ? WebSocketMessageType.Text : WebSocketMessageType.Binary, true, CancellationToken.None));

            // The sending ends after the last message of a ninaAPI that has closed, or when the client is gone
            Task overdue = receiving.ContinueWith(_ => Task.Delay(LastMessagesTimeout), TaskScheduler.Default).Unwrap();
            await Task.WhenAny(lost.Task, sending, overdue).ConfigureAwait(false);
            if (lost.Task.IsCompleted && lost.Task.Result is { } reason)
            {
                Logger.Warning($"v3: client {client.RemoteEndPoint} of {client.RequestUri.AbsolutePath} {reason} and gets disconnected");
            }
            bool allSent = sending.IsCompleted && !lost.Task.IsCompleted;
            // Abnormal does not send a close frame, which would wait behind a full buffer
            await CloseClient(allSent ? CodeForClient() : CloseStatusCode.Abnormal).ConfigureAwait(false);

            await CloseNina(receiving).ConfigureAwait(false);
            toNina.Complete();
            await Ignore(sending).ConfigureAwait(false);
            await Ignore(forwarding).ConfigureAwait(false);
        }

        private async Task ReceiveAsync()
        {
            try
            {
                var buffer = new byte[16 * 1024];
                using var message = new MemoryStream();
                while (true)
                {
                    WebSocketReceiveResult part = await nina.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).ConfigureAwait(false);
                    if (part.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, part.Count);
                    if (!part.EndOfMessage && message.Length <= MaximumWaiting) continue;

                    if (!toClient.Add(new Message(message.ToArray(), part.MessageType == WebSocketMessageType.Text)))
                    {
                        lost.TrySetResult("is too slow");
                        return;
                    }
                    message.SetLength(0);
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                Logger.Debug($"v3: {client.RequestUri.AbsolutePath} lost the Advanced API: {ex.Message}");
            }
            finally
            {
                toClient.Complete();
            }
        }

        /// <summary>The code of the ninaAPI, or 1001 "going away" when it ended without one.</summary>
        private CloseStatusCode CodeForClient() => nina.CloseStatus is { } status and not WebSocketCloseStatus.Empty
            ? (CloseStatusCode)status
            : CloseStatusCode.Away;

        private async Task CloseClient(CloseStatusCode code)
        {
            try
            {
                await client.WebSocket.CloseAsync(code).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Debug($"v3: closing client {client.RemoteEndPoint} failed: {ex.Message}");
            }
        }

        private async Task CloseNina(Task receiving)
        {
            using var limit = new CancellationTokenSource(CloseTimeout);
            try
            {
                await nina.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, limit.Token).ConfigureAwait(false);
                await receiving.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Debug($"v3: closing {client.RequestUri.AbsolutePath} of the Advanced API failed: {ex.Message}");
            }
            nina.Dispose();
        }

        private static async Task Ignore(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Debug($"v3: a relay to the Advanced API ended with {ex.Message}");
            }
        }
    }
}
