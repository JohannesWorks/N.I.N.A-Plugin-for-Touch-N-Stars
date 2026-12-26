using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using NINA.Core.Model.Equipment;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3;

internal sealed record BrightnessRequest : CommandRequest
{
    [JsonPropertyName("brightness")] public int? Brightness { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Brightness, "brightness", 0, int.MaxValue);
    }
}

/// <summary>A run with the fields of the old address; what is left out has the default of the assistant.</summary>
internal sealed record FlatsRequest : CommandRequest
{
    private static readonly string[] Modes = ["AutoExposure", "AutoBrightness", "SkyFlat"];

    [JsonPropertyName("mode")] public string Mode { get; init; }
    [JsonPropertyName("keepClosed")] public bool KeepClosed { get; init; }
    [JsonPropertyName("darkCount")] public int DarkCount { get; init; }
    [JsonPropertyName("targetName")] public string TargetName { get; init; }
    [JsonPropertyName("filters")] public List<FlatRunFilterConfig> Filters { get; init; }

    public FlatRunRequest Run => new() { Mode = Mode, KeepClosed = KeepClosed, DarkCount = DarkCount, TargetName = TargetName, Filters = Filters };

    public override void Check()
    {
        base.Check();
        if (Array.IndexOf(Modes, Mode) < 0) throw HttpException.BadRequest($"mode has to be one of {string.Join(", ", Modes)}");
        V3Http.Require(DarkCount, "darkCount", 0, 10000);
        if (!string.IsNullOrEmpty(TargetName)) V3Http.Require(TargetName, "targetName");
        if (Filters is not { Count: > 0 }) throw HttpException.BadRequest("The body needs filters");
        foreach (FlatRunFilterConfig filter in Filters)
        {
            if (filter == null) throw HttpException.BadRequest("A filter is null");
            V3Http.Require(filter.Count, "count", 1, 10000);
            V3Http.Require(filter.Gain, "gain", -1, int.MaxValue);
            V3Http.Require(filter.Offset, "offset", -1, int.MaxValue);
            V3Http.Require(filter.HistogramMean, "histogramMean", 0, 100);
            V3Http.Require(filter.MeanTolerance, "meanTolerance", 0, 100);
            V3Http.Require(filter.MinExposure, "minExposure", 0, 3600);
            V3Http.Require(filter.MaxExposure, "maxExposure", filter.MinExposure, 3600);
            V3Http.Require(filter.ExposureTime, "exposureTime", 0, 3600);
            V3Http.Require(filter.Brightness, "brightness", 0, int.MaxValue);
            V3Http.Require(filter.MinBrightness, "minBrightness", 0, int.MaxValue);
            V3Http.Require(filter.MaxBrightness, "maxBrightness", filter.MinBrightness, int.MaxValue);
        }
    }
}

internal record TrainedIndexRequest : CommandRequest
{
    [JsonPropertyName("index")] public int? Index { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Index, "index", 0, int.MaxValue);
    }
}

/// <summary>All values at once, with the names <c>GET</c> has: whoever changes one has read the others.</summary>
internal sealed record TrainedSettingRequest : TrainedIndexRequest
{
    public int? Filter { get; init; }
    public BinningValue Binning { get; init; }
    public int? Gain { get; init; }
    public int? Offset { get; init; }
    public int? Brightness { get; init; }
    public double? Time { get; init; }

    internal sealed record BinningValue(int? X, int? Y);

    public TrainedSetting Values => new((short)Filter.Value, new BinningMode((short)Binning.X.Value, (short)Binning.Y.Value),
        Gain.Value, Offset.Value, Brightness.Value, Time.Value);

    public override void Check()
    {
        base.Check();
        V3Http.Require(Filter, "Filter", -1, short.MaxValue);
        V3Http.Require(Binning?.X, "Binning.X", 1, 100);
        V3Http.Require(Binning?.Y, "Binning.Y", 1, 100);
        V3Http.Require(Gain, "Gain", -1, int.MaxValue);
        V3Http.Require(Offset, "Offset", -1, int.MaxValue);
        V3Http.Require(Brightness, "Brightness", -1, int.MaxValue);
        V3Http.Require(Time, "Time", -1, 86400);
    }
}

public sealed class FlatPanelController : CommandController
{
    private readonly FlatDeviceCommands flatDevice;

    internal FlatPanelController(FlatDeviceCommands flatDevice, RequestLog requests) : base(requests)
    {
        this.flatDevice = flatDevice;
    }

    [Route(HttpVerbs.Post, "/flatdevice/open")]
    public Task Open() => Run(flatDevice.Open);

    [Route(HttpVerbs.Post, "/flatdevice/close")]
    public Task Close() => Run(flatDevice.Close);

    [Route(HttpVerbs.Put, "/flatdevice/light")]
    public Task Light() => Run<EnabledRequest>(request => flatDevice.SetLight(request.Enabled.Value));

    [Route(HttpVerbs.Put, "/flatdevice/brightness")]
    public Task Brightness() => Run<BrightnessRequest>(request => flatDevice.SetBrightness(request.Brightness.Value));
}

public sealed class FlatsController : CommandController
{
    private readonly FlatsCommands flats;

    internal FlatsController(FlatsCommands flats, RequestLog requests) : base(requests)
    {
        this.flats = flats;
    }

    [Route(HttpVerbs.Post, "/flats/start")]
    public Task Start() => Run<FlatsRequest>(request => flats.Start(request.Run));

    [Route(HttpVerbs.Post, "/flats/stop")]
    public Task Stop() => Run(flats.Stop);

    [Route(HttpVerbs.Get, "/flats/trained-settings")]
    public Task ReadTrained() => V3Http.SendJson(HttpContext, ContractJson.Serialize(flats.ReadTrained()));

    [Route(HttpVerbs.Post, "/flats/add-trained-setting")]
    public Task AddTrained() => Run(flats.AddTrained);

    [Route(HttpVerbs.Put, "/flats/trained-setting")]
    public Task SetTrained() => Run<TrainedSettingRequest>(request => flats.SetTrained(request.Index.Value, request.Values));

    [Route(HttpVerbs.Post, "/flats/remove-trained-setting")]
    public Task RemoveTrained() => Run<TrainedIndexRequest>(request => flats.RemoveTrained(request.Index.Value));
}
