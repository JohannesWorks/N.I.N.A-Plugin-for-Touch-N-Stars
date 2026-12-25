using System.Net;
using System.Net.Sockets;

namespace TouchNStars.Tests;

internal static class TestPort
{
    /// <summary>A local port that is free right now.</summary>
    public static int Free()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
