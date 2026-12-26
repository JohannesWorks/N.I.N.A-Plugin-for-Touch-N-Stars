using System;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.WebSockets;
using NINA.Core.Utility;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.NinaApi;
using TouchNStars.Server.V3.Platform;

namespace TouchNStars.Server.V3;

/// <summary>
/// What lets the app get along with the plugin's port alone: the way to the ninaAPI for everything v3 does not have yet,
/// and manual slewing. Lives as long as the plugin's web server.
/// </summary>
internal sealed class SingleAddress(ISlewableMount mount, Func<Task<int?>> askNinaApiPort) : IDisposable
{
    private readonly ManualSlew slew = new(mount, message => Logger.Warning(message));

    /// <summary>Whether a client moves the mount, or it has not come to a stop yet.</summary>
    public bool IsMountSteered => slew.State.Phase != SlewPhase.Idle;

    /// <summary>Has to come before the module for "/api", which answers 404 for every address it does not know.</summary>
    public WebServer AddModules(WebServer server)
    {
        var link = new NinaApiLink(askNinaApiPort);
        server = server
            .WithModule(new NinaApiForwarder("/api/nina", link)
                .HandleHttpException(V3Http.HandleHttpException)
                .HandleUnhandledException(V3Http.HandleException))
            .WithModule(new NinaSocketGuard("/ws/nina", link));
        foreach (string name in NinaSocketGuard.Names) server = server.WithModule(WithErrors(new NinaSocketRelay($"/ws/nina/{name}")));
        return server
            .WithModule(new EventSocketGuard("/ws/mount"))
            .WithModule(WithErrors(new MountSocket("/ws/mount", slew)));
    }

    /// <summary>Stops the mount, if a client is moving it.</summary>
    public void Dispose()
    {
        slew.Dispose();
        (mount as IDisposable)?.Dispose();
    }

    private static WebSocketModule WithErrors(WebSocketModule module) => module
        .HandleHttpException(V3Http.HandleHttpException)
        .HandleUnhandledException(V3Http.HandleException);
}
