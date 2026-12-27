using NINA.Plugin.Messaging;
using System.ComponentModel;
using System.Reflection;
using NINA.Astrometry;
using NINA.Core.Enum;
using NINA.Core.Interfaces;
using NINA.Core.Locale;
using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Core.Utility.WindowService;
using NINA.Equipment.Equipment;
using NINA.Equipment.Equipment.MyDome;
using NINA.Equipment.Equipment.MyFilterWheel;
using NINA.Equipment.Equipment.MyFlatDevice;
using NINA.Equipment.Equipment.MyFocuser;
using NINA.Equipment.Equipment.MyGuider;
using NINA.Equipment.Equipment.MyRotator;
using NINA.Equipment.Equipment.MySafetyMonitor;
using NINA.Equipment.Equipment.MySwitch;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Equipment.MyWeatherData;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Image.Interfaces;
using NINA.Profile;
using NINA.Profile.Interfaces;
using NINA.WPF.Base.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using NINA.WPF.Base.Interfaces.ViewModel;
using NINA.WPF.Base.Utility.AutoFocus;

namespace TouchNStars.Tests.V3;

/// <summary>What the tests that run for every topic need from a device.</summary>
internal interface IFakeDevice
{
    int ConsumerCount { get; }

    /// <summary>Whether registering or unregistering throws.</summary>
    bool RegisterFails { set; }
    bool UnregisterFails { set; }

    /// <summary>Replaces the info by the sample of a connected or a disconnected device, without telling anybody.</summary>
    void Use(bool connected);

    /// <summary>From now on reading the info throws "driver gone".</summary>
    void Break();

    void Broadcast();

    /// <summary>How NINA connects to it.</summary>
    FakeConnection Connection { get; }
}

/// <summary>A mediator that hands over one info object, like NINA's: at once when registering and with every broadcast.</summary>
internal sealed class FakeDevice<TMediator, TConsumer, TInfo> : IFakeDevice
    where TMediator : class
    where TConsumer : class, IDeviceConsumer<TInfo>
    where TInfo : DeviceInfo, new()
{
    private readonly Func<TInfo> connected;

    /// <param name="other">Answers everything but registering; null for the default.</param>
    public FakeDevice(Func<TInfo> connected, Func<MethodInfo, object?[]?, object?>? other = null)
    {
        this.connected = connected;
        Info = connected();
        Connection = new FakeConnection(this);
        Mediator = InterfaceFake.Create<TMediator>((method, args) =>
        {
            switch (method.Name)
            {
                case "RegisterConsumer":
                    if (RegisterFails) throw new InvalidOperationException("driver gone");
                    Consumers.Add((TConsumer)args![0]!);
                    // Before NINA has created the handler of a mediator nobody is told anything
                    if (HasHandler) ((TConsumer)args[0]!).UpdateDeviceInfo(Info);
                    return null;
                case "RemoveConsumer":
                    if (UnregisterFails) throw new InvalidOperationException("driver gone");
                    Consumers.Remove((TConsumer)args![0]!);
                    return null;
                case "GetInfo": return Info;
                case "GetDevice": return Driver ?? other?.Invoke(method, args);
                default: return Connection.Answer(method) ?? Command?.Invoke(method, args) ?? other?.Invoke(method, args);
            }
        });
        InterfaceFake.SetViewModel(Mediator, Connection);
    }

    public FakeConnection Connection { get; }

    /// <summary>What NINA does when it is told to move or switch the device.</summary>
    public Func<MethodInfo, object?[]?, object?>? Command { get; set; }

    /// <summary>The device NINA is connected to.</summary>
    public IDevice? Driver { get; set; }

    public TMediator Mediator { get; }
    public List<TConsumer> Consumers { get; } = new();
    public TInfo Info { get; set; }
    public bool HasHandler { get; set; } = true;
    public bool RegisterFails { get; set; }
    public bool UnregisterFails { get; set; }
    public int ConsumerCount => Consumers.Count;

    public void Use(bool isConnected) => Info = isConnected ? connected() : new TInfo();

    public void Break() => typeof(TInfo).GetProperty("SupportedActions")!.SetValue(Info,
        InterfaceFake.Create<IList<string>>((_, _) => throw new InvalidOperationException("driver gone")));

    public void Broadcast() => Consumers.ToList().ForEach(c => c.UpdateDeviceInfo(Info));
}

/// <summary>Where NINA reports the images it has saved.</summary>
internal sealed class FakeImages
{
    private event EventHandler<ImageSavedEventArgs>? ImageSaved;
    private event Func<object, ImageSaveFailedEventArgs, Task>? ImageSaveFailed;

    public FakeImages() => Mediator = InterfaceFake.Create<IImageSaveMediator>((method, args) =>
    {
        switch (method.Name)
        {
            case "add_ImageSaved":
                // As NINA's mediator without a handler
                if (!HasHandler) throw new NullReferenceException();
                ImageSaved += (EventHandler<ImageSavedEventArgs>)args![0]!;
                return null;
            case "remove_ImageSaved":
                if (UnsubscribingFails) throw new InvalidOperationException("driver gone");
                ImageSaved -= (EventHandler<ImageSavedEventArgs>)args![0]!;
                return null;
            case "add_ImageSaveFailed": ImageSaveFailed += (Func<object, ImageSaveFailedEventArgs, Task>)args![0]!; return null;
            case "remove_ImageSaveFailed": ImageSaveFailed -= (Func<object, ImageSaveFailedEventArgs, Task>)args![0]!; return null;
            case "Enqueue": return Enqueue?.Invoke((IImageData)args![0]!, (Task<IRenderedImage>)args[1]!);
            default: return null;
        }
    });

    public IImageSaveMediator Mediator { get; }
    public bool HasHandler { get; set; } = true;
    public bool UnsubscribingFails { get; set; }
    public int Subscribers => ImageSaved?.GetInvocationList().Length ?? 0;
    public EventHandler<ImageSavedEventArgs>? Handler => ImageSaved;
    public void Save(ImageSavedEventArgs? image) => ImageSaved?.Invoke(this, image!);
    public Task Fail(ImageSaveFailedEventArgs image) => ImageSaveFailed?.Invoke(this, image) ?? Task.CompletedTask;

    /// <summary>What NINA does with a picture it is asked to save; it returns before the file is written.</summary>
    public Func<IImageData, Task<IRenderedImage>, Task>? Enqueue { get; set; }
}

/// <summary>The autofocus of NINA, or of the plugin that has taken over.</summary>
internal sealed class FakeAutofocus
{
    public FakeAutofocus()
    {
        Factory = InterfaceFake.Create<IAutoFocusVMFactory>((method, _) => method.Name != "Create" ? null :
            InterfaceFake.Create<IAutoFocusVM>((start, args) => start.Name == "StartAutoFocus" ? Run((FilterInfo?)args![0], (CancellationToken)args[1]!) : null));
        IWindowService window = InterfaceFake.Create<IWindowService>((method, _) =>
        {
            lock (WindowCalls) WindowCalls.Add(method.Name);
            return null;
        });
        Windows = InterfaceFake.Create<IWindowServiceFactory>((_, _) => window);
    }

    public IAutoFocusVMFactory Factory { get; }
    public IWindowServiceFactory Windows { get; }
    public List<string> WindowCalls { get; } = new();

    /// <summary>Null is what NINA returns if it did not work.</summary>
    public Func<FilterInfo?, CancellationToken, Task<AutoFocusReport?>> Run { get; set; } = (_, _) => Task.FromResult<AutoFocusReport?>(new AutoFocusReport());
}

/// <summary>All devices of a NINA, connected to begin with, and what else the topics read.</summary>
internal sealed class FakeRig
{
    private static readonly DateTime Time = new(2026, 12, 25, 21, 30, 15, 500, DateTimeKind.Utc);

    // The dome and the flat device deliver texts in NINA's language
    static FakeRig() => Loc.Instance.ReloadLocale("en-US");

    /// <summary>NINA's own.</summary>
    public MessageBroker Broker { get; } = new();

    /// <param name="more">Services only some tests need, such as the sequencer.</param>
    public FakeRig(params object[] more)
    {
        Camera = new FakeCamera { Info = FakeCamera.Connected() };
        Guider = new(ConnectedGuider, (method, args) =>
        {
            switch (method.Name)
            {
                case "GetDevice": return GuiderDevice?.Guider;
                case "add_GuideEvent":
                    // As NINA's mediator without a handler
                    if (!Guider!.HasHandler) throw new NullReferenceException();
                    GuideEvent += (EventHandler<IGuideStep>)args![0]!;
                    return null;
                case "remove_GuideEvent":
                    if (UnsubscribingFails) throw new InvalidOperationException("driver gone");
                    GuideEvent -= (EventHandler<IGuideStep>)args![0]!;
                    return null;
                default: return null;
            }
        });
        Follower = InterfaceFake.Create<IDomeFollower>((method, args) =>
        {
            switch (method.Name)
            {
                case "get_IsFollowing": return DomeIsFollowing;
                case "get_IsSynchronized": return DomeIsSynchronized;
                case "add_PropertyChanged": FollowerChanged += (PropertyChangedEventHandler)args![0]!; return null;
                case "GetSynchronizedDomeCoordinates": return DomeTarget?.Invoke((TelescopeInfo)args![0]!);
                case "IsDomeWithinTolerance": return Math.Abs(((Angle)args![0]!).Degree - ((TopocentricCoordinates)args[1]!).Azimuth.Degree) < 1;
                case "remove_PropertyChanged":
                    if (UnsubscribingFails) throw new InvalidOperationException("driver gone");
                    FollowerChanged -= (PropertyChangedEventHandler)args![0]!;
                    return null;
                default: return null;
            }
        });
        Profiles = new FakeProfiles(this);
        FilterSettings = Filters("L", "Ha");
        DomeSettings.RefuseUnsafeShutterMove = DomeSettings.RefuseUnsafeShutterOpenSansSafetyDevice = false;
        TelescopeSettings.FocalLength = 480;
        Focuser.Driver = FocuserDriver.Focuser();
        Rotator.Driver = RotatorDriver.Rotator();
        FlatDevice.Driver = InterfaceFake.Create<IFlatDevice>((method, _) => method.Name == "get_CoverState" ? CoverOfDriver?.Invoke() ?? FlatDevice.Info.CoverState : null);
        Dome.Driver = DomeDriver.Dome(() => Dome.Info.ShutterStatus);
        Devices = new Dictionary<string, IFakeDevice>
        {
            ["camera"] = Camera,
            ["mount"] = Mount,
            ["focuser"] = Focuser,
            ["filterwheel"] = FilterWheel,
            ["rotator"] = Rotator,
            ["dome"] = Dome,
            ["switch"] = Switch,
            ["flatdevice"] = FlatDevice,
            ["weather"] = Weather,
            ["safetymonitor"] = SafetyMonitor,
            ["guider"] = Guider
        };
        object[] services =
        [
            Camera.Mediator, Mount.Mediator, Focuser.Mediator, FilterWheel.Mediator, Rotator.Mediator, Dome.Mediator, Follower,
            Switch.Mediator, FlatDevice.Mediator, Weather.Mediator, SafetyMonitor.Mediator, Guider.Mediator, Profile, Images.Mediator,
            Autofocus.Factory, Autofocus.Windows, Imaging.Mediator, Solver.Factory, Files.Factory, Broker, StatusMediator()
        ];
#if PINS
        GuideCamera = new FakeCamera(handler => InterfaceFake.Create<IGuideCameraMediator>(handler), "Guide camera") { TempChangeRunning = false };
        GuideCamera.Use(true);
        Devices["guidecamera"] = GuideCamera;
        services = [.. services, GuideCamera.Mediator];
#endif
        Mediators = MediatorsScope.Create([.. services, .. more]);
    }

    /// <summary>The topics of this platform.</summary>
    public static IEnumerable<string> Topics => new FakeRig().Devices.Keys;

    public Mediators Mediators { get; }

    /// <summary>What the status bar of NINA showed, one after the other.</summary>
    public List<string> StatusLines { get; } = new();

    private NINA.WPF.Base.Interfaces.Mediator.IApplicationStatusMediator StatusMediator() =>
        InterfaceFake.Create<NINA.WPF.Base.Interfaces.Mediator.IApplicationStatusMediator>((method, args) =>
        {
            if (method.Name == "StatusUpdate") lock (StatusLines) StatusLines.Add(((NINA.Core.Model.ApplicationStatus)args![0]!).Status ?? "");
            return null;
        });

    public FakeImages Images { get; } = new();
    public FakeImaging Imaging { get; } = new();
    public FakeSolver Solver { get; } = new();
    public FakeFiles Files { get; } = new();
    public IImageSettings ImageSettings => Profiles.Active.ImageSettings;
    public ICameraSettings CameraSettings => Profiles.Active.CameraSettings;
    public ITelescopeSettings TelescopeSettings => Profiles.Active.TelescopeSettings;
    public IPlateSolveSettings PlateSolveSettings => Profiles.Active.PlateSolveSettings;

    public FakeMotionDevice FocuserDriver { get; } = new();
    public FakeMotionDevice RotatorDriver { get; } = new();
    public FakeMotionDevice DomeDriver { get; } = new();

    public FakeAutofocus Autofocus { get; } = new();

    /// <summary>What the driver of the flat panel says, null if NINA's info is up to date.</summary>
    public Func<CoverState>? CoverOfDriver { get; set; }

    /// <summary>Whether leaving an event of the guider, the dome follower or the profile throws.</summary>
    public bool UnsubscribingFails { get; set; }

    /// <summary>Every device by its topic.</summary>
    public Dictionary<string, IFakeDevice> Devices { get; }

    public FakeCamera Camera { get; }
#if PINS
    public FakeCamera GuideCamera { get; }
#endif
    public FakeDevice<ITelescopeMediator, ITelescopeConsumer, TelescopeInfo> Mount { get; } = new(ConnectedMount);
    public FakeDevice<IFocuserMediator, IFocuserConsumer, FocuserInfo> Focuser { get; } = new(ConnectedFocuser);
    public FakeDevice<IFilterWheelMediator, IFilterWheelConsumer, FilterWheelInfo> FilterWheel { get; } = new(ConnectedFilterWheel);
    public FakeDevice<IRotatorMediator, IRotatorConsumer, RotatorInfo> Rotator { get; } = new(ConnectedRotator);
    public FakeDevice<IDomeMediator, IDomeConsumer, DomeInfo> Dome { get; } = new(ConnectedDome);
    public FakeDevice<ISwitchMediator, ISwitchConsumer, SwitchInfo> Switch { get; } = new(ConnectedSwitch);
    public FakeDevice<IFlatDeviceMediator, IFlatDeviceConsumer, FlatDeviceInfo> FlatDevice { get; } = new(ConnectedFlatDevice);
    public FakeDevice<IWeatherDataMediator, IWeatherDataConsumer, WeatherDataInfo> Weather { get; } = new(ConnectedWeather);
    public FakeDevice<ISafetyMonitorMediator, ISafetyMonitorConsumer, SafetyMonitorInfo> SafetyMonitor { get; } = new(ConnectedSafetyMonitor);
    public FakeDevice<IGuiderMediator, IGuiderConsumer, GuiderInfo> Guider { get; }

    public FakeProfiles Profiles { get; }

    /// <summary>Subscribers of the filters; the event itself is out of reach in NINA's class.</summary>
    public int FilterSubscribers => ((PropertyChangedEventHandler?)typeof(SerializableINPC)
        .GetField(nameof(SerializableINPC.PropertyChanged), BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(FilterSettings))?.GetInvocationList().Length ?? 0;

    /// <summary>The filters of the active profile, in NINA's own class because of its notifications.</summary>
    public FilterWheelSettings FilterSettings
    {
        get => (FilterWheelSettings)Profiles.Active.FilterWheelSettings;
        set => Profiles.Active.FilterWheelSettings = value;
    }
    public IFocuserSettings FocuserSettings => Profiles.Active.FocuserSettings;
    public IDomeSettings DomeSettings => Profiles.Active.DomeSettings;
    public bool RotatorReverseInProfile => Profiles.Active.RotatorSettings.Reverse2;
    public IProfileService Profile => Profiles.Service;
    public int ProfileSubscribers => Profiles.Subscribers;

    public static FilterWheelSettings Filters(params string[] names)
    {
        var settings = new FilterWheelSettings();
        Edit(settings, filters =>
        {
            foreach (string name in names) filters.Add(new FilterInfo(name, 0, (short)filters.Count));
        });
        return settings;
    }

    public void EditFilters(Action<IList<FilterInfo>> edit) => Edit(FilterSettings, edit);

    /// <summary>NINA's list hands every change to the thread of the user interface, unless it is already there.</summary>
    public static void Edit(FilterWheelSettings settings, Action<IList<FilterInfo>> edit) => OutsideOfTheUI(() => edit(settings.FilterWheelFilters));

    public static void OutsideOfTheUI(Action edit)
    {
        SynchronizationContext? context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            edit();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    public void ChangeProfile(FilterWheelSettings filters)
    {
        FilterSettings = filters;
        Profiles.ReportChange();
    }

    public IDomeFollower Follower { get; }
    public bool DomeIsFollowing { get; set; } = true;
    public bool DomeIsSynchronized { get; set; } = true;

    /// <summary>Where NINA would turn the dome to for this mount.</summary>
    public Func<TelescopeInfo, TopocentricCoordinates?>? DomeTarget { get; set; }

    public static TopocentricCoordinates Horizontal(double azimuth) =>
        new(Angle.ByDegree(azimuth), Angle.ByDegree(40), Angle.ByDegree(48), Angle.ByDegree(11), 520, Clock);
    public event PropertyChangedEventHandler? FollowerChanged;
    public int FollowerSubscribers => FollowerChanged?.GetInvocationList().Length ?? 0;
    public void ReportFollower(string property) => FollowerChanged?.Invoke(Follower, new PropertyChangedEventArgs(property));

    public FakeGuiderDevice? GuiderDevice { get; set; } = new();
    public event EventHandler<IGuideStep>? GuideEvent;
    public int GuideStepSubscribers => GuideEvent?.GetInvocationList().Length ?? 0;

    /// <summary>First the event, then the info, as GuiderVM does it.</summary>
    public void Guide(double ra, double dec, double raDuration, double decDuration)
    {
        GuideEvent?.Invoke(this, InterfaceFake.Create<IGuideStep>((method, _) => method.Name switch
        {
            "get_RADistanceRaw" => ra,
            "get_DECDistanceRaw" => dec,
            "get_RADuration" => raDuration,
            "get_DECDuration" => decDuration,
            _ => null
        }));
        Guider.Broadcast();
    }

    private static T Device<T>(T info, string name) where T : DeviceInfo
    {
        info.Connected = true;
        info.Name = $"{name} driver";
        info.DisplayName = name;
        info.Description = $"The {name} of the tests";
        info.DriverInfo = "Simulator";
        info.DriverVersion = "1.0";
        info.DeviceId = $"{name}.Simulator";
        typeof(T).GetProperty("SupportedActions")!.SetValue(info, new List<string> { "Beep" });
        return info;
    }

    /// <summary>A clock for coordinates that stands still.</summary>
    private static readonly ICustomDateTime Clock = InterfaceFake.Create<ICustomDateTime>((method, _) => method.Name switch
    {
        "get_UtcNow" => Time,
        "get_Now" => Time.ToLocalTime(),
        _ => null
    });

    public static Coordinates Position(double ra, double dec) =>
        new(Angle.ByHours(ra), Angle.ByDegree(dec), Epoch.J2000, Time, Clock);

    /// <summary>On its way to a target.</summary>
    public static TelescopeInfo ConnectedMount() => Device(new TelescopeInfo
    {
        Coordinates = Position(5.5, -5.25),
        RightAscension = 5.5,
        RightAscensionString = "05:30:00",
        Declination = -5.25,
        DeclinationString = "-05° 15' 00\"",
        EquatorialSystem = Epoch.J2000,
        HasUnknownEpoch = true,
        Altitude = 35.5,
        AltitudeString = "35° 30' 00\"",
        Azimuth = 170.25,
        AzimuthString = "170° 15' 00\"",
        SideOfPier = PierSide.pierWest,
        SiderealTime = 5.25,
        SiderealTimeString = "05:15:00",
        HoursToMeridianString = "00:15:00",
        TimeToMeridianFlip = 0.5,
        TimeToMeridianFlipString = "00:30:00",
        UTCDate = DateTime.SpecifyKind(Time, DateTimeKind.Unspecified), // as drivers often deliver it
        Slewing = true,
        TargetCoordinates = Position(5.75, 10.5),
        TargetSideOfPier = PierSide.pierEast,
        AtPark = true,
        AtHome = true,
        IsPulseGuiding = true,
        TrackingEnabled = true,
        TrackingRate = new TrackingRate { TrackingMode = TrackingMode.Custom, CustomRightAscensionRate = 0.01, CustomDeclinationRate = -0.02 },
        TrackingModes = new List<TrackingMode> { TrackingMode.Sidereal, TrackingMode.Custom, TrackingMode.Stopped },
        PrimaryAxisRates = new List<(double, double)> { (0, 0.5), (1, 4) },
        SecondaryAxisRates = new List<(double, double)> { (0, 2) },
        GuideRateRightAscensionArcsecPerSec = 7.5,
        GuideRateDeclinationArcsecPerSec = 7.25,
        SiteLatitude = 48.125,
        SiteLongitude = 11.5,
        SiteElevation = 520,
        AlignmentMode = AlignmentMode.GermanPolar,
        CanFindHome = true,
        CanPark = true,
        CanSetPark = true,
        CanSetTrackingEnabled = true,
        CanSetDeclinationRate = true,
        CanSetRightAscensionRate = true,
        CanMovePrimaryAxis = true,
        CanMoveSecondaryAxis = true,
        CanPulseGuide = true,
        CanSetPierSide = true,
        CanSlew = true,
        CanSlewAltAz = true
    }, "Mount");

    public static FocuserInfo ConnectedFocuser() => Device(new FocuserInfo
    {
        Position = 12500,
        StepSize = 1.25,
        Temperature = 4.5,
        IsMoving = true,
        IsSettling = true,
        TempComp = true,
        TempCompAvailable = true,
#if PINS
        CanReverse = true,
        Reverse = true,
        CanSetMaxStep = true,
        MaxStep = 60000
#endif
    }, "Focuser");

    public static FilterWheelInfo ConnectedFilterWheel() => Device(new FilterWheelInfo
    {
        IsMoving = true,
        SelectedFilter = new FilterInfo("Ha", 0, 1)
    }, "Filter wheel");

    public static RotatorInfo ConnectedRotator() => Device(new RotatorInfo
    {
        CanReverse = true,
        Reverse = true,
        MechanicalPosition = 120.5f,
        Position = 90.25f,
        StepSize = 0.5f,
        IsMoving = true,
        Synced = true
    }, "Rotator");

    public static DomeInfo ConnectedDome() => Device(new DomeInfo
    {
        ShutterStatus = ShutterState.ShutterOpening,
        Azimuth = 180.5,
        Altitude = 45.25,
        Slewing = true,
        AtPark = true,
        AtHome = true,
        CanSetShutter = true,
        CanSetPark = true,
        CanSetAzimuth = true,
        CanSyncAzimuth = true,
        CanPark = true,
        CanFindHome = true,
        DriverCanFollow = true,
        DriverFollowing = true,
        ApplicationFollowing = true
    }, "Dome");

    public static SwitchInfo ConnectedSwitch() => Device(new SwitchInfo
    {
        WritableSwitches = new(new List<IWritableSwitch> { new FakeSwitch(0, "Port 1", 1) { TargetValue = 1 }, new FakeSwitch(1, "Dew heater", 40) { Maximum = 255, StepSize = 5, TargetValue = 60 } }),
        ReadonlySwitches = new(new List<ISwitch> { new FakeSwitch(2, "Input voltage", 12.25) })
    }, "Switch");

    public static FlatDeviceInfo ConnectedFlatDevice() => Device(new FlatDeviceInfo
    {
        CoverState = CoverState.Closed,
        LightOn = true,
        Brightness = 80,
        MinBrightness = 1,
        MaxBrightness = 255,
        SupportsOpenClose = true,
        SupportsOnOff = true
    }, "Flat device");

    /// <summary>A station without a sensor for the sky quality.</summary>
    public static WeatherDataInfo ConnectedWeather() => Device(new WeatherDataInfo
    {
        AveragePeriod = 0.5,
        CloudCover = 12.5,
        DewPoint = 1.5,
        Humidity = 80.5,
        Pressure = 1013.25,
        RainRate = 0.25,
        SkyBrightness = 0.125,
        SkyQuality = double.NaN,
        SkyTemperature = -18.5,
        StarFWHM = 2.5,
        Temperature = 4.75,
        WindDirection = 270,
        WindGust = 5.5,
        WindSpeed = 3.25
    }, "Weather");

    public static SafetyMonitorInfo ConnectedSafetyMonitor() => Device(new SafetyMonitorInfo { IsSafe = true }, "Safety monitor");

    public static GuiderInfo ConnectedGuider() => Device(new GuiderInfo
    {
        CanClearCalibration = true,
        CanSetShiftRate = true,
        CanGetLockPosition = true,
        RMSError = new RMSError(0.25, 0.5, 1, 1.5, 0.75, 2),
        PixelScale = 2
    }, "Guider");
}

internal sealed class FakeSwitch(short id, string name, double value) : IWritableSwitch
{
    public short Id { get; } = id;
    public string Name { get; } = name;
    public string Description { get; } = $"{name} of the tests";
    public double Value { get; set; } = value;
    public double Minimum { get; init; }
    public double Maximum { get; init; } = 1;
    public double StepSize { get; init; } = 1;
    public double TargetValue { get; set; }

    // Both would ask the device
    public bool Poll() => throw new InvalidOperationException("must not be called");
    public void SetValue() => throw new InvalidOperationException("must not be called");
}

/// <summary>The guider NINA is connected to.</summary>
internal sealed class FakeGuiderDevice
{
    private string state = "Guiding";
    private event PropertyChangedEventHandler? Changed;

    public FakeGuiderDevice() => Guider = InterfaceFake.Create<IGuider>((method, args) =>
    {
        switch (method.Name)
        {
            case "get_State":
                string answer = state;
                WhileReading?.Invoke();
                return answer;
            case "add_PropertyChanged": Changed += (PropertyChangedEventHandler)args![0]!; return null;
            case "remove_PropertyChanged": Changed -= (PropertyChangedEventHandler)args![0]!; return null;
            default: return null;
        }
    });

    public IGuider Guider { get; }

    /// <summary>Runs after the state was read, before the reader has it.</summary>
    public Action? WhileReading { get; set; }
    public int Subscribers => Changed?.GetInvocationList().Length ?? 0;

    public void Become(string newState)
    {
        state = newState;
        Changed?.Invoke(Guider, new PropertyChangedEventArgs(nameof(IGuider.State)));
    }
}
