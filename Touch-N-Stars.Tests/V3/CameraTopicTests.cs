using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using NINA.Core.Enum;
using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using TouchNStars.Server.V3.Platform;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>The camera mediator as far as the topic uses it.</summary>
internal sealed class FakeCamera : IFakeDevice
{
    private readonly string? name;

    public FakeCamera() : this(handler => InterfaceFake.Create<ICameraMediator>(handler))
    {
    }

    /// <param name="create">Creates the mediator from its handler; PINS has a second kind of camera mediator.</param>
    /// <param name="name">Replaces the name of the connected camera, to tell two of them apart.</param>
    public FakeCamera(Func<Func<MethodInfo, object?[]?, object?>, ICameraMediator> create, string? name = null)
    {
        this.name = name;
        Connection = new FakeConnection(this) { TempChangeRunning = true };
        Mediator = create((method, args) =>
        {
            switch (method.Name)
            {
                case "get_TargetTemp":
                    WhileReading?.Invoke();
                    if (ReadFails) throw new InvalidOperationException("driver gone");
                    return TargetTemp;
                case "get_AtTargetTemp": return true; // the mediator's own idea of it, which must not be used
                case "get_TempChangeRunning":
                    TempChangeRunningReads++;
                    return TempChangeRunning;
                case "RegisterConsumer":
                    if (RegisterFails) throw new InvalidOperationException("driver gone");
                    Consumers.Add((ICameraConsumer)args![0]!);
                    ((ICameraConsumer)args[0]!).UpdateDeviceInfo(Info);
                    return null;
                case "RemoveConsumer":
                    if (UnregisterFails) throw new InvalidOperationException("driver gone");
                    Consumers.Remove((ICameraConsumer)args![0]!);
                    return null;
                case "GetInfo": return Info;
                case "RegisterCaptureBlock":
                    if (CaptureBlock != null) throw new Exception("CameraMediator already blocked by " + CaptureBlock);
                    CaptureBlock = args![0];
                    return null;
                case "ReleaseCaptureBlock":
                    if (CaptureBlock == args![0]) CaptureBlock = null;
                    return null;
                case "IsFreeToCapture": return CaptureBlock == null || CaptureBlock == args![0];
                case "GetDevice": return Driver;
                default: return Connection.Answer(method) ?? Command?.Invoke(method, args);
            }
        });
        InterfaceFake.SetViewModel(Mediator, Connection);
    }

    public ICameraMediator Mediator { get; }
    public FakeConnection Connection { get; }
    public List<ICameraConsumer> Consumers { get; } = new();
    public CameraInfo Info { get; set; } = Disconnected();
    public double TargetTemp { get; set; } = -10;

    /// <summary>What NINA does when it is told to do something with the camera.</summary>
    public Func<MethodInfo, object?[]?, object?>? Command { get; set; }

    /// <summary>The camera NINA is connected to.</summary>
    public NINA.Equipment.Interfaces.IDevice? Driver { get; set; }

    /// <summary>Whoever takes pictures and keeps everybody else from it.</summary>
    public object? CaptureBlock { get; set; }
    /// <summary>PINS reads it from the mediator, NINA has it only in the view model.</summary>
    public bool TempChangeRunning { get => Connection.TempChangeRunning; set => Connection.TempChangeRunning = value; }
    public int TempChangeRunningReads { get; private set; }
    public bool ReadFails { get; set; }
    public bool RegisterFails { get; set; }
    public bool UnregisterFails { get; set; }
    public int ConsumerCount => Consumers.Count;

    /// <summary>Runs in the middle of a copy: after the temperatures were taken, before the target.</summary>
    public Action? WhileReading { get; set; }

    public void Use(bool connected)
    {
        ReadFails = false;
        Info = connected ? Connected() : Disconnected();
        if (connected && name != null) Info.DisplayName = name;
    }

    public void Break() => ReadFails = true;

    public void Broadcast() => Consumers.ToList().ForEach(c => c.UpdateDeviceInfo(Info));

    /// <summary>What NINA has before the first connect and after a disconnect.</summary>
    public static CameraInfo Disconnected() => new() { ExposureEndTime = Time };

    /// <summary>A cooled camera in the middle of an exposure, whose driver does not know its gain in electrons.</summary>
    public static CameraInfo Connected() => new()
    {
        Connected = true,
        Name = "Simulator",
        DisplayName = "N.I.N.A. Simulator Camera",
        Description = "A camera",
        DriverInfo = "Simulator",
        DriverVersion = "1.0",
        DeviceId = "4C0BBF74-0D95-41F6-AAD8-D6D58668CF2C",
        SupportedActions = new List<string> { "FanSpeed" },
        CameraState = CameraStates.Exposing,
        IsExposing = true,
        ExposureEndTime = Time,
        LastDownloadTime = 1.25,
        ExposureMin = 0.001,
        ExposureMax = 3600,
        Temperature = -9.8,
        TemperatureSetPoint = -10,
        CanSetTemperature = true,
        CoolerOn = true,
        CoolerPower = 42.5,
        HasDewHeater = true,
        DewHeaterOn = true,
        Gain = 100,
        DefaultGain = 90,
        GainMin = 0,
        GainMax = 500,
        CanGetGain = true,
        CanSetGain = true,
        Gains = new List<int> { 0, 100, 200 },
        Offset = 30,
        DefaultOffset = 20,
        OffsetMin = 1,
        OffsetMax = 255,
        CanSetOffset = true,
        USBLimit = 40,
        USBLimitMin = 35,
        USBLimitMax = 100,
        CanSetUSBLimit = true,
        ElectronsPerADU = double.NaN,
        BinX = 2,
        BinY = 1,
        BinningModes = new AsyncObservableCollection<BinningMode>(new[] { new BinningMode(1, 1), new BinningMode(2, 2) }),
        ReadoutMode = 1,
        ReadoutModeForSnapImages = 2,
        ReadoutModeForNormalImages = 3,
        ReadoutModes = new List<string> { "Default", "High gain" },
        XSize = 6248,
        YSize = 4176,
        PixelSize = 3.76,
        BitDepth = 16,
        SensorType = SensorType.RGGB,
        BayerOffsetX = 1,
        BayerOffsetY = 2,
        CanSubSample = true,
        IsSubSampleEnabled = true,
        SubSampleX = 10,
        SubSampleY = 20,
        SubSampleWidth = 640,
        SubSampleHeight = 480,
        HasShutter = true,
        HasBattery = true,
        Battery = 77,
        CanShowLiveView = true,
        LiveViewEnabled = true
    };

    // As NINA sets it: local time
    private static readonly DateTime Time = new DateTime(2026, 12, 25, 21, 30, 15, 500, DateTimeKind.Utc).ToLocalTime();
}

public class CameraTopicTests
{
    // ninaAPI/Utility/CoreUtility.cs: what WriteToResponse serializes with
    private static readonly JsonSerializerOptions NinaApiOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        Converters = { new JsonStringEnumConverter() }
    };

    private static string Json(CameraInfo info, FakeCamera camera) => ContractJson.Serialize(CameraTopic.From(info, camera.Mediator));

    [Fact]
    public void A_connected_camera_matches_the_fixture()
        => ContractFixtures.AssertMatches($"topics/camera.connected.{ContractFixtures.Platform}.json", Json(FakeCamera.Connected(), new FakeCamera()));

    [Fact]
    public void A_disconnected_camera_matches_the_fixture()
        => ContractFixtures.AssertMatches($"topics/camera.disconnected.{ContractFixtures.Platform}.json",
            Json(FakeCamera.Disconnected(), new FakeCamera { TempChangeRunning = false }));

    [Theory]
    [InlineData(-10, -10, true, false, true, true)]
    [InlineData(-9.8, -10, true, false, false, true)]
    [InlineData(-9, -10, true, false, false, true)]
    [InlineData(-11, -10, true, false, false, true)]
    [InlineData(-8.9, -10, true, false, false, false)]
    [InlineData(-10, -10, true, true, true, false)] // a ramp is running
    [InlineData(-10, -10, false, false, true, false)] // the cooler is off
    [InlineData(double.NaN, double.NaN, true, false, false, false)]
    public void The_target_temperature_is_reached_as_the_ninaAPI_of_the_platform_says(
        double temperature, double setPoint, bool coolerOn, bool tempChangeRunning, bool onNina, bool onPins)
    {
        CameraInfo info = FakeCamera.Connected();
        info.Temperature = temperature;
        info.TemperatureSetPoint = setPoint;
        info.CoolerOn = coolerOn;
        CameraTopic topic = CameraTopic.From(info, new FakeCamera { TempChangeRunning = tempChangeRunning }.Mediator);
#if PINS
        Assert.Equal(onPins, topic.AtTargetTemp);
        _ = onNina;
#else
        Assert.Equal(onNina, topic.AtTargetTemp);
        _ = onPins;
#endif
        Assert.Equal(tempChangeRunning, topic.TempChangeRunning);
    }

#if PINS
    [Fact]
    public void The_running_ramp_is_read_once_so_that_the_two_fields_agree()
    {
        var camera = new FakeCamera();
        CameraTopic.From(FakeCamera.Connected(), camera.Mediator);
        Assert.Equal(1, camera.TempChangeRunningReads);
    }
#endif

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void Every_field_of_the_ninaAPI_is_there_with_the_same_value(bool connected, bool atTargetOnNina, bool atTargetOnPins)
    {
        CameraInfo info = connected ? FakeCamera.Connected() : FakeCamera.Disconnected();
        JsonObject old = JsonSerializer.SerializeToNode(info, NinaApiOptions)!.AsObject();
        // The ninaAPI adds these three itself, the last one on PINS only; here it is on NINA, too
        old["TargetTemp"] = -10.0;
        old["TempChangeRunning"] = true;
#if PINS
        old["AtTargetTemp"] = atTargetOnPins;
        _ = atTargetOnNina;
#else
        old["AtTargetTemp"] = atTargetOnNina;
        _ = atTargetOnPins;
#endif
        JsonObject topic = JsonNode.Parse(Json(info, new FakeCamera()))!.AsObject();

        // The same moment, but in UTC
        Assert.EndsWith("Z", (string)topic["ExposureEndTime"]!);
        Assert.Equal(DateTimeOffset.Parse((string)old["ExposureEndTime"]!), DateTimeOffset.Parse((string)topic["ExposureEndTime"]!));
        old.Remove("ExposureEndTime");
        topic.Remove("ExposureEndTime");

        Assert.Equal(old.Select(f => f.Key).Order(), topic.Select(f => f.Key).Order());
        Assert.All(old, f => Assert.True(JsonNode.DeepEquals(f.Value, topic[f.Key]), $"{f.Key}: {f.Value} became {topic[f.Key]}"));
    }

    [Fact]
    public void A_new_CameraInfo_property_does_not_go_unnoticed()
    {
        var names = typeof(CameraTopic).GetProperties().Select(p => p.Name).ToHashSet();
        Assert.All(typeof(CameraInfo).GetProperties(BindingFlags.Public | BindingFlags.Instance), p => Assert.Contains(p.Name, names));
    }

    [Fact]
    public void Values_that_are_not_a_number_are_written_by_name()
    {
        CameraInfo info = FakeCamera.Connected();
        info.Temperature = double.NaN;
        info.TemperatureSetPoint = double.NaN;
        info.CoolerPower = double.PositiveInfinity;
        JsonNode topic = JsonNode.Parse(Json(info, new FakeCamera()))!;
        Assert.Equal("NaN", (string?)topic["Temperature"]);
        Assert.Equal("Infinity", (string?)topic["CoolerPower"]);
        Assert.False((bool)topic["AtTargetTemp"]!);
    }

    [Fact]
    public void The_topic_keeps_the_values_of_the_moment_although_NINA_goes_on_using_the_same_instance()
    {
        var time = new ManualTimeProvider();
        using var state = new LiveState(V3Platform.Capabilities, time);
        using EventSubscription client = state.Subscribe();
        client.Messages.TryRead(out _);
        var camera = new FakeCamera { Info = FakeCamera.Connected() };
        using var source = new CameraSource("camera", camera.Mediator, state, Assert.Fail);
        source.Start();

        // Changed after the callback, before the publisher runs; no new callback
        camera.Info.Temperature = 99;
        camera.Info.Gains.Add(300);
        camera.Info.BinningModes[0].X = 9;
        time.Run();
        JsonNode first = JsonNode.Parse(client.Messages.TryRead(out string? message) ? message : "null")!["data"]!;
        Assert.Equal(-9.8, (double)first["Temperature"]!);
        Assert.Equal(3, first["Gains"]!.AsArray().Count);
        Assert.Equal(1, (int)first["BinningModes"]![0]!["X"]!);

        // The same instance again is still recognized as a change
        camera.Broadcast();
        time.Advance(TimeSpan.FromSeconds(1));
        JsonNode second = JsonNode.Parse(client.Messages.TryRead(out message) ? message : "null")!["data"]!;
        Assert.Equal(99, (double)second["Temperature"]!);
    }

    [Fact]
    public void The_source_is_registered_only_between_start_and_dispose()
    {
        using var state = new LiveState(V3Platform.Capabilities, new ManualTimeProvider());
        var camera = new FakeCamera();
        var source = new CameraSource("camera", camera.Mediator, state, Assert.Fail);
        Assert.Empty(camera.Consumers);
        source.Start();
        Assert.Single(camera.Consumers);
        source.Dispose();
        Assert.Empty(camera.Consumers);
    }

    [Fact]
    public void An_older_copy_never_replaces_a_newer_one()
    {
        // NINA calls back from its poll and from the thread of an exposure.
        var time = new ManualTimeProvider();
        using var state = new LiveState(V3Platform.Capabilities, time);
        var camera = new FakeCamera();
        using var source = new CameraSource("camera", camera.Mediator, state, Assert.Fail);
        using var copying = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        camera.WhileReading = () =>
        {
            camera.WhileReading = null;
            copying.Set();
            goOn.Wait(TimeSpan.FromSeconds(20));
        };

        var older = new Thread(() => source.UpdateDeviceInfo(new CameraInfo { Temperature = 1 })) { IsBackground = true };
        older.Start();
        Assert.True(copying.Wait(TimeSpan.FromSeconds(20)));
        var newer = new Thread(() => source.UpdateDeviceInfo(new CameraInfo { Temperature = 2 })) { IsBackground = true };
        newer.Start();
        newer.Join(TimeSpan.FromMilliseconds(500)); // without a lock it is through long before
        goOn.Set();
        Assert.True(older.Join(TimeSpan.FromSeconds(20)) && newer.Join(TimeSpan.FromSeconds(20)));

        time.Run();
        Assert.Equal(2, (double)JsonNode.Parse(Topic(state))!["Temperature"]!);
    }

    [Fact]
    public void A_camera_that_cannot_be_read_is_logged_once_until_it_recovers()
    {
        var log = new List<string>();
        using var state = new LiveState(V3Platform.Capabilities, new ManualTimeProvider());
        var camera = new FakeCamera { ReadFails = true };
        using var source = new CameraSource("camera", camera.Mediator, state, log.Add);
        source.Start();
        for (int i = 0; i < 5; i++) camera.Broadcast();
        Assert.Contains("driver gone", Assert.Single(log));

        camera.ReadFails = false;
        camera.Broadcast();
        camera.ReadFails = true;
        camera.Broadcast();
        Assert.Equal(2, log.Count);
    }

    [Fact]
    public void A_camera_that_cannot_be_read_becomes_an_error_and_recovers()
    {
        var time = new ManualTimeProvider();
        using var state = new LiveState(V3Platform.Capabilities, time);
        var camera = new FakeCamera { ReadFails = true };
        using var source = new CameraSource("camera", camera.Mediator, state, _ => { });
        source.Start();
        time.Run();
        ContractFixtures.AssertMatches("topics/camera.error.json", Topic(state));

        camera.ReadFails = false;
        camera.Broadcast();
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.DoesNotContain("error", JsonNode.Parse(Topic(state))!.AsObject().Select(f => f.Key));
    }

    private static string Topic(LiveState state) => JsonNode.Parse(state.GetStateJson())!["topics"]!["camera"]!.ToJsonString();
}
