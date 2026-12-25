using System;
using EmbedIO;
using NINA.Core.Utility;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using TouchNStars.Server.V3.Platform;

namespace TouchNStars.Server.V3;

/// <summary>
/// The <c>/api/v3</c> contract on the plugin's web server. Lives as long as that server; a restart begins a new session.
/// </summary>
internal sealed class V3Server : IDisposable
{
    private readonly LiveState state;
    private readonly CameraSource camera;

    public V3Server(ICameraMediator camera)
    {
        state = new LiveState(V3Platform.Capabilities, logWarning: message => Logger.Warning(message));
        this.camera = new CameraSource(camera, state, message => Logger.Error(message));
    }

    /// <summary>Has to come before the module for "/api", which answers 404 for every address it does not know.</summary>
    public WebServer AddModules(WebServer server) => server
        .WithModule(new V3ApiModule("/api/v3")
            .Add(() => new StateController(state)))
        .WithModule(new EventSocketGuard("/ws/events"))
        .WithModule(new EventSocket("/ws/events", state)
            .HandleHttpException(V3Http.HandleHttpException)
            .HandleUnhandledException(V3Http.HandleException));

    public void Start() => camera.Start();

    public void Dispose()
    {
        camera.Dispose();
        state.Dispose();
    }
}
