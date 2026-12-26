using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace TouchNStars.Server.V3.NinaApi;

/// <summary>The way to the web server of the ninaAPI on this computer. Clients never name a host or a port.</summary>
/// <param name="askPort">The port the ninaAPI names now; null or negative when it is not there.</param>
internal sealed class NinaApiLink(Func<Task<int?>> askPort)
{
    public const string NotRunning = "ninaApi.notRunning";

    private const int SioTcpInitialRto = unchecked((int)0x98000011);
    /// <summary>TCP_INITIAL_RTO_PARAMETERS: the default round trip time and TCP_INITIAL_RTO_NO_SYN_RETRANSMISSIONS.</summary>
    private static readonly byte[] NoSynRetransmissions = [0xff, 0xff, 0xfe, 0];

    /// <summary>The port, asked for every time because the ninaAPI can be restarted on another one; null when it is not there.</summary>
    public async Task<int?> FindPort() => await askPort().ConfigureAwait(false) is { } port and > 0 and <= 65535 ? port : null;

    /// <summary>
    /// Sends exactly one request. .NET repeats a request up to three times, even a POST, when the server closes the
    /// connection without an answer, and the ninaAPI would then move the mount again. So the second connection fails.
    /// </summary>
    public static HttpMessageInvoker ForOneRequest()
    {
        bool connected = false;
        return new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ActivityHeadersPropagator = null,
            // Header bytes arrive at the other side as they came
            RequestHeaderEncodingSelector = (_, _) => Encoding.Latin1,
            ResponseHeaderEncodingSelector = (_, _) => Encoding.UTF8,
            ConnectCallback = async (context, cancellation) =>
            {
                if (connected) throw new IOException("The connection was closed without an answer");
                connected = true;
                return await Connect(context.DnsEndPoint.Port, cancellation).ConfigureAwait(false);
            }
        });
    }

    private static async Task<Stream> Connect(int port, System.Threading.CancellationToken cancellation)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            // Windows tries a refused local connection again for two seconds otherwise
            if (OperatingSystem.IsWindows()) socket.IOControl(SioTcpInitialRto, NoSynRetransmissions, null);
            await socket.ConnectAsync(IPAddress.Loopback, port, cancellation).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
