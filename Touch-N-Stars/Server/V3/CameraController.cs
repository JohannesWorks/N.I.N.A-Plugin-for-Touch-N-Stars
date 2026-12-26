using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3;

internal record ExposureRequest : CommandRequest
{
    private const double LongestExposure = 24 * 60 * 60;

    [JsonPropertyName("duration")] public double? Duration { get; init; }
    [JsonPropertyName("gain")] public int? Gain { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Duration, "duration", 0, LongestExposure);
        if (Gain != null) V3Http.Require(Gain, "gain", 0, int.MaxValue);
    }
}

internal sealed record CaptureRequest : ExposureRequest
{
    [JsonPropertyName("save")] public bool Save { get; init; }
    [JsonPropertyName("solve")] public bool Solve { get; init; }
    [JsonPropertyName("detectStars")] public bool DetectStars { get; init; }
    [JsonPropertyName("targetName")] public string TargetName { get; init; } = "Snapshot";

    public override void Check()
    {
        base.Check();
        V3Http.Require(TargetName, "targetName");
    }

    public CaptureOptions Options => new(Duration.Value, Gain, Save, Solve, DetectStars, TargetName);
}

internal sealed record AbortRequest : CommandRequest
{
    /// <summary>Also an exposure no client has started.</summary>
    [JsonPropertyName("others")] public bool Others { get; init; }
}

internal sealed record CoolRequest : WarmRequest
{
    [JsonPropertyName("temperature")] public double? Temperature { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Temperature, "temperature", -100, 50);
    }
}

internal record WarmRequest : CommandRequest
{
    [JsonPropertyName("minutes")] public double? Minutes { get; init; }

    public override void Check()
    {
        base.Check();
        if (Minutes != null) V3Http.Require(Minutes, "minutes", 0, 24 * 60);
    }
}

internal sealed record BinningRequest : CommandRequest
{
    [JsonPropertyName("x")] public short? X { get; init; }
    [JsonPropertyName("y")] public short? Y { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(X, "x", 1, short.MaxValue);
        V3Http.Require(Y, "y", 1, short.MaxValue);
    }
}

internal sealed record UsbLimitRequest : CommandRequest
{
    [JsonPropertyName("limit")] public int? Limit { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Limit, "limit", 0, int.MaxValue);
    }
}

internal sealed record ReadoutRequest : CommandRequest
{
    /// <summary>The position in <c>ReadoutModes</c>.</summary>
    [JsonPropertyName("mode")] public int? Mode { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Mode, "mode", 0, short.MaxValue);
    }
}

/// <summary>What there is for each camera of the rig.</summary>
internal sealed record CameraSlot(CameraCommands Commands, CaptureCommands Captures);

/// <summary>The camera and the guide camera of PINS, which can do the same except for what is done with a picture afterwards.</summary>
public sealed class CameraController : CommandController
{
    private const string Main = "camera";

    private readonly IReadOnlyDictionary<string, CameraSlot> cameras;

    /// <param name="cameras">By topic.</param>
    internal CameraController(IReadOnlyDictionary<string, CameraSlot> cameras, RequestLog requests) : base(requests)
    {
        this.cameras = cameras;
    }

    [Route(HttpVerbs.Post, "/{topic}/capture")]
    public Task Capture(string topic) => With(topic, camera => topic == Main
        ? Run<CaptureRequest>(request => camera.Captures.Capture(request.Options))
        : Run<ExposureRequest>(request => camera.Captures.CaptureOnly(request.Duration.Value, request.Gain)));

    [Route(HttpVerbs.Post, "/{topic}/abort-exposure")]
    public Task AbortExposure(string topic) => With(topic, camera => Run<AbortRequest>(request => camera.Captures.AbortAsync(request.Others)));

    [Route(HttpVerbs.Post, "/{topic}/cool")]
    public Task Cool(string topic) => With(topic, camera => Run<CoolRequest>(request => camera.Commands.Cool(request.Temperature.Value, request.Minutes)));

    [Route(HttpVerbs.Post, "/{topic}/warm")]
    public Task Warm(string topic) => With(topic, camera => Run<WarmRequest>(request => camera.Commands.Warm(request.Minutes)));

    [Route(HttpVerbs.Post, "/{topic}/stop-temperature-change")]
    public Task StopTemperatureChange(string topic) => With(topic, camera => Run(camera.Commands.StopTemperatureChangeAsync));

    [Route(HttpVerbs.Put, "/{topic}/dew-heater")]
    public Task DewHeater(string topic) => With(topic, camera => Run<EnabledRequest>(request => camera.Commands.SetDewHeaterAsync(request.Enabled.Value)));

    [Route(HttpVerbs.Put, "/{topic}/binning")]
    public Task Binning(string topic) => With(topic, camera => Run<BinningRequest>(request => camera.Commands.SetBinningAsync(request.X.Value, request.Y.Value)));

    [Route(HttpVerbs.Put, "/{topic}/usb-limit")]
    public Task UsbLimit(string topic) => With(topic, camera => Run<UsbLimitRequest>(request => camera.Commands.SetUsbLimitAsync(request.Limit.Value)));

    [Route(HttpVerbs.Put, "/{topic}/readout-mode")]
    public Task ReadoutMode(string topic) => With(topic, camera => Run<ReadoutRequest>(request => camera.Commands.SetReadoutModeAsync(request.Mode.Value)));

    [Route(HttpVerbs.Put, "/{topic}/readout-mode/images")]
    public Task ReadoutModeForImages(string topic) =>
        With(topic, camera => Run<ReadoutRequest>(request => camera.Commands.SetReadoutModeForImagesAsync(request.Mode.Value)));

    [Route(HttpVerbs.Put, "/{topic}/readout-mode/snapshots")]
    public Task ReadoutModeForSnapshots(string topic) =>
        With(topic, camera => Run<ReadoutRequest>(request => camera.Commands.SetReadoutModeForSnapshotsAsync(request.Mode.Value)));

    private Task With(string topic, Func<CameraSlot, Task> run)
    {
        if (cameras.TryGetValue(topic, out CameraSlot camera)) return run(camera);
        if (topic != EquipmentController.GuideCamera) throw HttpException.NotFound();
        return V3Http.SendResult(HttpContext, EquipmentController.NoGuideCamera);
    }
}
