using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using EmbedIO.WebApi;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Integrations.Livestack;
using TouchNStars.Server.V3.Integrations.Tppa;

namespace TouchNStars.Server.V3;

internal sealed record TppaStartRequest : CommandRequest
{
    [JsonPropertyName("manualMode")] public bool? ManualMode { get; init; }
    [JsonPropertyName("startFromCurrentPosition")] public bool? StartFromCurrentPosition { get; init; }
    [JsonPropertyName("eastDirection")] public bool? EastDirection { get; init; }
    [JsonPropertyName("exposureTime")] public double? ExposureTime { get; init; }
    [JsonPropertyName("gain")] public int? Gain { get; init; }
    [JsonPropertyName("binning")] public int? Binning { get; init; }
    [JsonPropertyName("filter")] public string Filter { get; init; }

    public TppaSettings Settings => new()
    {
        ManualMode = ManualMode.Value,
        StartFromCurrentPosition = StartFromCurrentPosition.Value,
        EastDirection = EastDirection,
        ExposureTime = ExposureTime,
        Gain = Gain,
        Binning = (short?)Binning,
        Filter = Filter
    };

    public override void Check()
    {
        base.Check();
        // TPPA keeps what an earlier message has set, and where the mount goes must not depend on that
        V3Http.Require(ManualMode, "manualMode");
        V3Http.Require(StartFromCurrentPosition, "startFromCurrentPosition");
        if (ExposureTime != null) V3Http.Require(ExposureTime, "exposureTime", 0.001, 3600);
        if (Gain != null) V3Http.Require(Gain, "gain", -1, int.MaxValue);
        if (Binning != null) V3Http.Require(Binning, "binning", 1, 100);
        if (Filter != null) V3Http.Require(Filter, "filter");
    }
}

internal record StackTargetRequest : CommandRequest
{
    [JsonPropertyName("target")] public string Target { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Target, "target");
    }
}

internal sealed record CombineRequest : StackTargetRequest
{
    [JsonPropertyName("red")] public string Red { get; init; }
    [JsonPropertyName("green")] public string Green { get; init; }
    [JsonPropertyName("blue")] public string Blue { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Red, "red");
        V3Http.Require(Green, "green");
        V3Http.Require(Blue, "blue");
    }
}

public sealed class TppaCommandController : CommandController
{
    private readonly TppaCommands tppa;

    internal TppaCommandController(TppaCommands tppa, RequestLog requests) : base(requests)
    {
        this.tppa = tppa;
    }

    [Route(HttpVerbs.Post, "/tppa/start")]
    public Task Start() => Run<TppaStartRequest>(request => tppa.StartAsync(request.Settings));

    [Route(HttpVerbs.Post, "/tppa/stop")]
    public Task Stop() => Run(tppa.StopAsync);

    [Route(HttpVerbs.Post, "/tppa/pause")]
    public Task Pause() => Run(tppa.PauseAsync);

    [Route(HttpVerbs.Post, "/tppa/resume")]
    public Task Resume() => Run(tppa.ResumeAsync);
}

public sealed class LivestackCommandController : CommandController
{
    private readonly LivestackCommands livestack;

    internal LivestackCommandController(LivestackCommands livestack, RequestLog requests) : base(requests)
    {
        this.livestack = livestack;
    }

    [Route(HttpVerbs.Post, "/livestack/start")]
    public Task Start() => Run(livestack.StartAsync);

    [Route(HttpVerbs.Post, "/livestack/stop")]
    public Task Stop() => Run(livestack.StopAsync);

    [Route(HttpVerbs.Post, "/livestack/reset")]
    public Task Reset() => Run(livestack.ResetAsync);

    [Route(HttpVerbs.Post, "/livestack/combine")]
    public Task Combine() => Run<CombineRequest>(request =>
        livestack.CombineAsync(request.Target, new ColorFilters(request.Red, request.Green, request.Blue)));

    [Route(HttpVerbs.Post, "/livestack/remove-combination")]
    public Task RemoveCombination() => Run<StackTargetRequest>(request => livestack.RemoveCombinationAsync(request.Target));

    [Route(HttpVerbs.Get, "/livestack/images/{id}")]
    public Task ReadImage(string id, [QueryField] string maxDimension, [QueryField] string quality) => V3Http.SendPicture(HttpContext, livestack.FindImage(id,
        V3Http.Number(maxDimension, "maxDimension", 16, ImagesController.LargestDimension),
        V3Http.Number(quality, "quality", 1, 100) ?? ImagesController.DefaultQuality), V3Http.NeverChanges, "livestack");
}
