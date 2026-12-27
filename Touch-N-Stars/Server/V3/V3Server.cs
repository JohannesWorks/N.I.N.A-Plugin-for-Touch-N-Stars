using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EmbedIO;
using System.Linq;
using NINA.Core.Utility;
using NINA.Equipment.Equipment;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Interfaces.ViewModel;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using TouchNStars.Server.V3.Integrations;
using TouchNStars.Server.V3.Integrations.Livestack;
using TouchNStars.Server.V3.Integrations.Tppa;
using TouchNStars.Server.V3.Platform;
using TouchNStars.Utility;

namespace TouchNStars.Server.V3;

/// <summary>
/// The <c>/api/v3</c> contract on the plugin's web server. Lives as long as that server; a restart begins a new session.
/// </summary>
internal sealed class V3Server : IDisposable
{
    /// <summary>One for each of the twelve devices, and some more for everybody else.</summary>
    private const int Threads = 32;

    private readonly LiveState state;
    private readonly List<ITopicSource> sources;
    private readonly Dialogs dialogs;
    private readonly RequestLog requests;
    private readonly Jobs jobs;
    private readonly Connections connections;
    private readonly DriverExtras extras;
    private readonly FilterWheelCommands filterWheel;
    private readonly FocuserCommands focuser;
    private readonly RotatorCommands rotator;
    private readonly DomeCommands dome;
    private readonly SwitchCommands switches;
    private readonly ProfileCommands profiles;
    private readonly RigRecorder recorder;
    private readonly FlatDeviceCommands flatDevice;
    private readonly FlatsCommands flats;
    private readonly GuiderCommands guider;
    private readonly ImageCommands images;
    private readonly ISlewableMount slewableMount;
    private readonly MountCommands mount;
    private readonly SequenceCommands sequence;
    private readonly TppaCommands tppa;
    private readonly LivestackCommands livestack;
    private readonly StorageCommands storage;
    private readonly FileCommands files;

    /// <summary>The camera and, where there is one, the guide camera, by topic.</summary>
    private readonly Dictionary<string, CameraSlot> cameras;

    /// <summary>The connected device of the topics whose driver has more than NINA knows, null while there is none.</summary>
    private readonly Dictionary<string, Func<IDevice>> drivers;

    /// <param name="dialogHost">Only for tests, like everything that follows.</param>
    /// <param name="autofocusReports">The folder.</param>
    /// <param name="busyReason">Why something outside of the jobs uses a device, null if nothing does.</param>
    /// <param name="findAssembly">Finds another plugin.</param>
    public V3Server(Mediators nina, IDialogHost dialogHost = null, string autofocusReports = null,
        Func<RigDevices, string> busyReason = null, INinaLog ninaLog = null, IFlatRuns flatRuns = null, TimeProvider mountTime = null, TimeProvider jobsTime = null,
        Func<string, ForeignAssembly> findAssembly = null, IUsbDrives usbDrives = null)
    {
        ninaLog ??= new NinaLog();
        // No errors: on PINS every ERROR in the log can sound the alarm
        Action<string> logWarning = message => Logger.Warning(message);
        state = new LiveState(V3Platform.Capabilities, logWarning: logWarning);
        dialogs = new Dialogs(dialogHost ?? V3Platform.CreateDialogHost(logWarning), state.Session);
        requests = new RequestLog(logWarning);
        jobs = new Jobs(state, logWarning, jobsTime);
        var autofocusHost = new AutofocusHost(nina, autofocusReports ?? CoreUtility.AfPath);
        List<ITopicSource> work = CreateWorkSources(nina, autofocusHost, state, logWarning);
        var profile = new ProfileSource(nina.Profile, state, logWarning);
        PollingSource flatsTopic = work.OfType<PollingSource>().Single(source => source.Topic == "flats");
        recorder = new RigRecorder(nina, ninaLog, logWarning);
        bool IsSequenceRunning() => NinaViewModel.IsAnySequenceRunning(nina.Sequence);
        var tppaPlugin = new TppaPlugin(nina.MessageBroker, findAssembly);
        var tppaSource = new TppaSource(tppaPlugin, nina.MessageBroker, IsSequenceRunning, state, logWarning);
        var livestackPlugin = new LivestackPlugin(nina.MessageBroker, findAssembly);
        var livestackSource = new LivestackSource(livestackPlugin, state, logWarning);
        usbDrives ??= UsbDrives.OfThisComputer();
        string ImageFolder() => nina.Profile.ActiveProfile?.ImageFileSettings?.FilePath;
        var storageSource = new StorageSource(usbDrives, ImageFolder, state, logWarning);
        bool IsRigBusy() => IsSequenceRunning() || nina.Camera.GetInfo()?.IsExposing == true;
        storage = new StorageCommands(usbDrives, storageSource, ImageFolder, IsRigBusy, jobs, logWarning);
        files = new FileCommands(IsRigBusy, jobs);
        sources =
        [
            .. CreateSources(nina, state, logWarning),
            new PollingSource("dialogs", dialogs.ReadAsync, state, logWarning),
            jobs,
            .. work,
            profile,
            recorder,
            new PluginsSource([tppaPlugin, livestackPlugin], state, logWarning),
            tppaSource,
            livestackSource,
            storageSource,
            .. V3Platform.ApplicationSources(state, logWarning)
        ];

        busyReason ??= BusyReason;
        var calls = new DriverCalls(logWarning);
        var autofocus = new AutofocusStarter(nina, work.OfType<AutofocusSource>().Single(), new CameraBlock("camera", nina.Camera, IsSequenceRunning));
        var others = new OtherUsers(busyReason, () => autofocus.IsRunning);
        connections = new Connections(CreateConnections(nina), jobs, ninaLog);
        ImagesSource imagesSource = work.OfType<ImagesSource>().Single();
        var solver = new PictureSolver(nina);
        // A picture takes several times its size of memory, wherever it comes from
        var oneRendering = new SemaphoreSlim(1, 1);
        images = new ImageCommands(imagesSource, new PictureRenderer(nina), solver, jobs, oneRendering, logWarning);
        cameras = new Dictionary<string, CameraSlot> { ["camera"] = CreateCamera("camera", RigDevices.Camera, nina.Camera, IsSequenceRunning) };
        // The sequences have nothing to do with it
        if (V3Platform.GuideCamera(nina) is { } guideCamera)
        {
            cameras["guidecamera"] = CreateCamera("guidecamera", RigDevices.GuideCamera, guideCamera, () => false);
        }
        extras = new DriverExtras(calls, jobs, topic => topic switch
        {
            "focuser" => others.Refuse(topic, RigDevices.Focuser),
            "filterwheel" => others.Refuse(topic, RigDevices.FilterWheel),
            "flatdevice" => others.Refuse(topic, RigDevices.FlatPanel),
            "rotator" => others.Refuse(topic, RigDevices.None),
            _ => cameras[topic].Commands.RefuseChange()
        });
        filterWheel = new FilterWheelCommands(nina, jobs, others);
        focuser = new FocuserCommands(nina, jobs, calls, autofocus, others, autofocusHost.ReadReport);
        rotator = new RotatorCommands(nina, jobs, calls, others);
        dome = new DomeCommands(nina, jobs, calls, () => SecureObservatoryService.Instance.IsRunning);
        switches = new SwitchCommands(nina, jobs);
        profiles = new ProfileCommands(nina, jobs, others, profile, logWarning);
        flatDevice = new FlatDeviceCommands(nina, jobs, others);
        flats = new FlatsCommands(nina, jobs, others, flatRuns ?? new FlatRuns(), flatsTopic.RefreshAsync);
        guider = new GuiderCommands(nina, jobs, calls, others, ninaLog, recorder, state.Session);
        slewableMount = V3Platform.CreateSlewableMount(nina);
        ManualSlew = new ManualSlew(slewableMount, logWarning, mountTime);
        mount = new MountCommands(nina, jobs, calls, others, slewableMount, ManualSlew, new CameraBlock("mount", nina.Camera, IsSequenceRunning), ninaLog,
            () => SecureObservatoryService.Instance.IsParking, logWarning);
        sequence = new SequenceCommands(nina, jobs, new DriverCalls(logWarning, who: "NINA"), others, ninaLog, () => mount.IsAtWork);
        tppa = new TppaCommands(nina, tppaPlugin, tppaSource, jobs, others, new CameraBlock("tppa", nina.Camera, IsSequenceRunning), IsSequenceRunning,
            () => ManualSlew.State.Phase != SlewPhase.Idle, logWarning);
        ManualSlew.StopRequested += tppa.StopMoving;
        livestack = new LivestackCommands(nina, livestackPlugin, livestackSource, jobs, oneRendering);
        drivers = new Dictionary<string, Func<IDevice>>
        {
            ["filterwheel"] = () => Connected(nina.FilterWheel),
            ["focuser"] = () => Connected(nina.Focuser),
            ["rotator"] = () => Connected(nina.Rotator),
            ["flatdevice"] = () => Connected(nina.FlatDevice),
            ["camera"] = () => Connected(nina.Camera)
        };
        if (V3Platform.GuideCamera(nina) is { } second) drivers["guidecamera"] = () => Connected(second);

        CameraSlot CreateCamera(string topic, RigDevices device, ICameraMediator camera, Func<bool> isSequenceRunning)
        {
            var block = new CameraBlock(topic, camera, isSequenceRunning);
            return new CameraSlot(
                new CameraCommands(topic, device, camera, block, nina, jobs, calls, others),
                new CaptureCommands(topic, device, camera, block, nina, jobs, calls, others, imagesSource, solver));
        }
    }

    /// <summary>For <c>/ws/mount</c>: whoever moves the mount and whoever stops it have to know of each other.</summary>
    public ManualSlew ManualSlew { get; }

    /// <summary>A capture and the opening of the cover are jobs of this contract, and those keep out of each other's way by themselves.</summary>
    internal static string BusyReason(RigDevices devices) => 
        ImagingActivity.BusyReason(devices, ActivityNames.Sequence, ActivityNames.Capture, ActivityNames.CoverOpening);

    private static IDevice Connected<THandler, TConsumer, TInfo>(IDeviceMediator<THandler, TConsumer, TInfo> mediator)
        where THandler : IDeviceVM<TInfo>
        where TConsumer : IDeviceConsumer<TInfo>
        where TInfo : DeviceInfo => mediator.GetInfo()?.Connected == true ? mediator.GetDevice() : null;

    /// <summary>Everything NINA can connect to, by topic.</summary>
    private static Dictionary<string, IDeviceConnection> CreateConnections(Mediators nina)
    {
        var connections = new Dictionary<string, IDeviceConnection>
        {
            ["camera"] = Create(nina.Camera),
            ["mount"] = Create(nina.Telescope),
            ["focuser"] = Create(nina.Focuser),
            ["filterwheel"] = Create(nina.FilterWheel),
            ["rotator"] = Create(nina.Rotator),
            ["dome"] = Create(nina.Dome),
            ["switch"] = Create(nina.Switch),
            ["flatdevice"] = Create(nina.FlatDevice),
            ["weather"] = Create(nina.WeatherData),
            ["safetymonitor"] = Create(nina.SafetyMonitor),
            ["guider"] = Create(nina.Guider)
        };
        if (V3Platform.GuideCamera(nina) is { } guideCamera) connections["guidecamera"] = Create(guideCamera);
        return connections;

        static IDeviceConnection Create<THandler, TConsumer, TInfo>(IDeviceMediator<THandler, TConsumer, TInfo> mediator)
            where THandler : IDeviceVM<TInfo>
            where TConsumer : IDeviceConsumer<TInfo>
            where TInfo : DeviceInfo => new DeviceConnection<THandler, TConsumer, TInfo>(mediator);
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
            new ImagesSource(nina.ImageSaveMediator, nina.Imaging, nina.ImageHistory, state, logWarning, time)
        ];
    }

    /// <summary>Has to come before the module for "/api", which answers 404 for every address it does not know.</summary>
    public WebServer AddModules(WebServer server) => server
        .WithModule(new V3ApiModule("/api/v3")
            .Add(() => new StateController(state))
            .Add(() => new DialogsController(dialogs, requests))
            .Add(() => new JobsController(jobs))
            .Add(() => new FilterWheelController(filterWheel, extras, drivers["filterwheel"], requests))
            .Add(() => new FocuserController(focuser, extras, drivers["focuser"], requests))
            .Add(() => new RotatorController(rotator, extras, drivers["rotator"], requests))
            .Add(() => new DomeController(dome, requests))
            .Add(() => new SwitchController(switches, requests))
            .Add(() => new ProfilesController(profiles, requests))
            .Add(() => new ApplicationController(recorder, state.Session))
            .Add(() => new FlatPanelController(flatDevice, requests))
            .Add(() => new FlatsController(flats, requests))
            .Add(() => new GuiderController(guider, requests))
            .Add(() => new ImagesController(images, requests))
            .Add(() => new MountCommandController(mount, requests))
            .Add(() => new SequenceCommandController(sequence, requests))
            .Add(() => new TppaCommandController(tppa, requests))
            .Add(() => new LivestackCommandController(livestack, requests))
            .Add(() => new StorageController(storage, requests))
            .Add(() => new FilesController(files, requests))
            .Add(() => new CameraController(cameras, requests))
            .Add(() => new EquipmentController(connections, extras, drivers, requests)))
        .WithModule(new EventSocketGuard("/ws/events"))
        .WithModule(new EventSocket("/ws/events", state)
            .HandleHttpException(V3Http.HandleHttpException)
            .HandleUnhandledException(V3Http.HandleException));

    /// <summary>For the tests, which have only one drive.</summary>
    internal FileCommands Files => files;

    public void Start()
    {
        MakeRoomForDrivers();
        sources.ForEach(source => source.Start());
    }

    /// <summary>
    /// Many drivers block their thread until they are connected, one per device. .NET adds only about one thread a second
    /// to the few it starts with, one per processor, so connecting a whole rig would keep everybody waiting, this server
    /// and NINA alike. It only allows them to be created at once; unused ones end again.
    /// </summary>
    private static void MakeRoomForDrivers()
    {
        ThreadPool.GetMinThreads(out int workers, out int completionPorts);
        if (workers < Threads) ThreadPool.SetMinThreads(Threads, completionPorts);
    }

    public void Dispose()
    {
        // First of all, the mount must not go on moving because of a client that steers it
        ManualSlew.Dispose();
        (slewableMount as IDisposable)?.Dispose();
        // The next server would not know of them and could start a second one
        jobs.CancelTypes("storage.copy", "files.copy", "files.move");
        sources.ForEach(source => source.Dispose());
        state.Dispose();
    }
}
