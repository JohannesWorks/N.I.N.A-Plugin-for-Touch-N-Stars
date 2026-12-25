using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using EmbedIO;
using NINA.Core.Utility;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using TouchNStars.Server.V3.Platform;
using TouchNStars.Utility;

namespace TouchNStars.Server.V3;

/// <summary>
/// The <c>/api/v3</c> contract on the plugin's web server. Lives as long as that server; a restart begins a new session.
/// </summary>
internal sealed class V3Server : IDisposable
{
    private readonly LiveState state;
    private readonly List<ITopicSource> sources;
    private readonly Dialogs dialogs;
    private readonly RequestLog requests;

    /// <param name="dialogHost">Only for tests, as the folder of the autofocus reports.</param>
    public V3Server(Mediators nina, IDialogHost dialogHost = null, string autofocusReports = null)
    {
        // No errors: on PINS every ERROR in the log can sound the alarm
        Action<string> logWarning = message => Logger.Warning(message);
        state = new LiveState(V3Platform.Capabilities, logWarning: logWarning);
        dialogs = new Dialogs(dialogHost ?? V3Platform.CreateDialogHost(logWarning), state.Session);
        requests = new RequestLog(logWarning);
        sources =
        [
            .. CreateSources(nina, state, logWarning),
            new PollingSource("dialogs", dialogs.ReadAsync, state, logWarning),
            .. CreateWorkSources(nina, new AutofocusHost(nina, autofocusReports ?? CoreUtility.AfPath), state, logWarning),
            .. V3Platform.ApplicationSources(state, logWarning)
        ];
    }

    /// <summary>The devices of this rig, one source per topic.</summary>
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

    /// <summary>What the rig is working on.</summary>
    internal static List<ITopicSource> CreateWorkSources(
        Mediators nina, IAutofocusHost autofocus, LiveState state, Action<string> logWarning, TimeProvider time = null)
    {
        var sequence = new SequenceReader(nina.Sequence, time);
        return
        [
            new PollingSource("sequence", () => Task.FromResult<object>(sequence.Read()), state, logWarning, time),
            new AutofocusSource(nina.Focuser, autofocus, state, logWarning, time),
            new PollingSource("flats", () => Task.FromResult(FlatWizardService.GetStatus()), state, logWarning, time),
            new ImagesSource(nina.ImageSaveMediator, nina.ImageHistory, state, logWarning, time)
        ];
    }

    /// <summary>Has to come before the module for "/api", which answers 404 for every address it does not know.</summary>
    public WebServer AddModules(WebServer server) => server
        .WithModule(new V3ApiModule("/api/v3")
            .Add(() => new StateController(state))
            .Add(() => new DialogsController(dialogs, requests)))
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
