using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO.WebSockets;
using NINA.Core.Utility;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3;

/// <summary>
/// <c>/ws/mount</c>: passes the messages of the clients to <see cref="ManualSlew"/> and tells all of them what the mount
/// does. A client that does not read is disconnected, which ends its movement.
/// </summary>
internal sealed class MountSocket : WebSocketModule
{
    private const int MaximumWaiting = 100;
    /// <summary>Stands in the queue for the state at the moment it is sent, so the last one sent is always the newest.</summary>
    private const string CurrentState = "";

    private readonly ManualSlew slew;
    private readonly ConcurrentDictionary<IWebSocketContext, Client> clients = new();

    public MountSocket(string urlPath, ManualSlew slew) : base(urlPath, true)
    {
        this.slew = slew;
        slew.Changed += _ => SendToAll(CurrentState);
        slew.StopFailed += error => SendToAll(ErrorMessage(error, null));
    }

    protected override Task OnClientConnectedAsync(IWebSocketContext context)
    {
        var client = new Client(context);
        clients[context] = client;
        client.Send(CurrentState);
        _ = Task.Run(() => ServeAsync(client));
        return Task.CompletedTask;
    }

    protected override Task OnClientDisconnectedAsync(IWebSocketContext context)
    {
        if (clients.TryRemove(context, out Client client)) slew.Leave(client.Slew);
        return Task.CompletedTask;
    }

    // Without waiting for anything: EmbedIO goes on with the next message at the first await
    protected override Task OnMessageReceivedAsync(IWebSocketContext context, byte[] buffer, IWebSocketReceiveResult result)
    {
        if (!clients.TryGetValue(context, out Client client)) return Task.CompletedTask;
        MountMessage message = null;
        ErrorInfo error;
        try
        {
            message = ContractJson.Deserialize<MountMessage>(buffer) ?? throw new JsonException("The message is null");
            error = Handle(client.Slew, message);
        }
        catch (JsonException ex)
        {
            error = Invalid(ex.Message);
        }
        catch (Exception ex)
        {
            Logger.Warning($"v3: a message for manual slewing failed: {ex}");
            error = new ErrorInfo("server.unexpected", ex.Message);
        }

        if (error != null)
        {
            // Whatever it should have been, it was not "go on"
            slew.Release(client.Slew, message?.Press);
            client.Send(ErrorMessage(error, message?.Press));
        }
        client.Send(CurrentState);
        return Task.CompletedTask;
    }

    private ErrorInfo Handle(SlewClient client, MountMessage message)
    {
        if (message.Type == "stop") return slew.Stop(client, message.Press);
        if (message.Press is not { } press) return Invalid("The message needs a press");
        switch (message.Type)
        {
            case "move":
                return ParseDirection(message.Direction) is { } direction
                    ? slew.Move(client, press, direction, message.Rate)
                    : Invalid("The direction has to be north, south, east or west");
            case "hold":
                slew.Hold(client, press);
                return null;
            case "release":
                slew.Release(client, press);
                return null;
            default:
                return Invalid("The type has to be move, hold, release or stop");
        }
    }

    private static ErrorInfo Invalid(string reason) => new("request.invalid", reason);

    private static SlewDirection? ParseDirection(string name) => name switch
    {
        "north" => SlewDirection.North,
        "south" => SlewDirection.South,
        "east" => SlewDirection.East,
        "west" => SlewDirection.West,
        _ => null
    };

    private void SendToAll(string message)
    {
        foreach (Client client in clients.Values) client.Send(message);
    }

    /// <summary>Runs until the client is gone or too slow.</summary>
    private async Task ServeAsync(Client client)
    {
        // Not only the sending: with a full TCP buffer it hangs for as long as the connection exists
        await Task.WhenAny(SendAllAsync(client), client.Queue.Overflow).ConfigureAwait(false);
        try
        {
            // Abnormal does not send a close frame, which would wait behind the same full buffer
            await client.Context.WebSocket.CloseAsync(CloseStatusCode.Abnormal).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Debug($"v3: closing mount client {client.Context.RemoteEndPoint} failed: {ex.Message}");
        }
    }

    private async Task SendAllAsync(Client client)
    {
        try
        {
            await foreach (string message in client.Queue.Messages.ReadAllAsync().ConfigureAwait(false))
            {
                string text = message == CurrentState ? StateMessage(slew.State, client.Slew) : message;
                await client.Context.WebSocket.SendAsync(Encoding.GetBytes(text), true).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Logger.Debug($"v3: mount client {client.Context.RemoteEndPoint} is gone: {ex.Message}");
        }
    }

    private static string StateMessage(SlewState state, SlewClient client)
    {
        bool yours = state.Client == client;
        return ContractJson.Serialize(new
        {
            type = "state",
            state = state.Phase.ToString().ToLowerInvariant(),
            direction = state.Direction?.ToString().ToLowerInvariant(),
            yours,
            press = yours ? state.Press : null
        });
    }

    private static string ErrorMessage(ErrorInfo error, long? press) =>
        ContractJson.Serialize(new { type = "error", code = error.Code, message = error.Message, press });

    private sealed class Client
    {
        public readonly IWebSocketContext Context;
        public readonly SlewClient Slew;
        public readonly EventSubscription Queue = new(MaximumWaiting, _ => { });

        public Client(IWebSocketContext context)
        {
            Context = context;
            Slew = new SlewClient(
                () => context.WebSocket.State == System.Net.WebSockets.WebSocketState.Open && !Queue.Overflow.IsCompleted,
                (press, error) => Send(ErrorMessage(error, press)));
        }

        public void Send(string message) => Queue.TryEnqueue(message);
    }

    private sealed record MountMessage(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("press")] long? Press,
        [property: JsonPropertyName("direction")] string Direction,
        [property: JsonPropertyName("rate")] double? Rate);
}
