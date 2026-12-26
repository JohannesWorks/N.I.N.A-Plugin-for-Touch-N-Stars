using EmbedIO.WebSockets;
using System;
using System.Text;
using System.Threading.Tasks;
using TouchNStars.Server;
using Xunit;

namespace TouchNStars.Tests;

public class MountControlSocketTests
{
    private sealed class OpenSocket : MountControlSocket
    {
        public OpenSocket() : base("/ws/mount-control")
        {
        }

        public Task Receive(IWebSocketContext context, string message)
            => OnMessageReceivedAsync(context, Encoding.UTF8.GetBytes(message), null!);
    }

    private static IWebSocketContext Client(Func<Task> send)
    {
        IWebSocket socket = InterfaceFake.Create<IWebSocket>((method, _) => method.Name == nameof(IWebSocket.SendAsync) ? send() : null);
        return InterfaceFake.Create<IWebSocketContext>((method, _) => method.Name == "get_" + nameof(IWebSocketContext.WebSocket) ? socket : null);
    }

    /// <summary>
    /// The app was closed during a press. An exception here ends the whole process: on the test Pi it took PINS down.
    /// </summary>
    [Fact]
    public async Task A_client_that_is_gone_before_the_answer_does_not_throw()
    {
        int sends = 0;
        using var module = new OpenSocket();
        IWebSocketContext context = Client(() =>
        {
            sends++;
            throw new InvalidOperationException("This operation isn't available in: Closed");
        });

        await module.Receive(context, "{\"direction\":\"nowhere\"}");
        await module.Receive(context, "no JSON");

        Assert.Equal(2, sends);
    }
}
