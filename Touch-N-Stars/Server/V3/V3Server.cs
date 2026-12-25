using System;
using System.Collections.Generic;
using EmbedIO;
using NINA.Core.Utility;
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
    private readonly List<ITopicSource> sources;

    public V3Server(Mediators nina)
    {
        // No errors: on PINS every ERROR in the log can sound the alarm
        Action<string> logWarning = message => Logger.Warning(message);
        state = new LiveState(V3Platform.Capabilities, logWarning: logWarning);
        sources = CreateSources(nina, state, logWarning);
    }

    /// <summary>Everything this rig can report, one source per topic.</summary>
    internal static List<ITopicSource> CreateSources(Mediators nina, LiveState state, Action<string> logWarning)
    {
        List<ITopicSource> sources =
        [
            new CameraSource("camera", nina.Camera, state, logWarning),
            new MountSource(nina.Telescope, state, logWarning),
            new FocuserSource(nina.Focuser, state, logWarning),
            new FilterWheelSource(nina.FilterWheel, nina.Profile, state, logWarning),
            new RotatorSource(nina.Rotator, state, logWarning),
            new DomeSource(nina.Dome, nina.DomeFollower, state, logWarning),
            new SwitchSource(nina.Switch, state, logWarning),
            new FlatDeviceSource(nina.FlatDevice, state, logWarning),
            new WeatherSource(nina.WeatherData, state, logWarning),
            new SafetyMonitorSource(nina.SafetyMonitor, state, logWarning),
            new GuiderSource(nina.Guider, state, logWarning)
        ];
        if (V3Platform.GuideCamera(nina) is { } guideCamera)
        {
            sources.Add(new CameraSource("guidecamera", guideCamera, state, logWarning));
        }
        return sources;
    }

    /// <summary>Has to come before the module for "/api", which answers 404 for every address it does not know.</summary>
    public WebServer AddModules(WebServer server) => server
        .WithModule(new V3ApiModule("/api/v3")
            .Add(() => new StateController(state)))
        .WithModule(new EventSocketGuard("/ws/events"))
        .WithModule(new EventSocket("/ws/events", state)
            .HandleHttpException(V3Http.HandleHttpException)
            .HandleUnhandledException(V3Http.HandleException));

    public void Start() => sources.ForEach(source => source.Start());

    public void Dispose()
    {
        sources.ForEach(source => source.Dispose());
        state.Dispose();
    }
}
