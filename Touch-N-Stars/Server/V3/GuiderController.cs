using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3;

internal sealed record GuidingRequest : CommandRequest
{
    [JsonPropertyName("calibrate")] public bool? Calibrate { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Calibrate, "calibrate");
    }
}

public sealed class GuiderController : CommandController
{
    private readonly GuiderCommands guider;

    internal GuiderController(GuiderCommands guider, RequestLog requests) : base(requests)
    {
        this.guider = guider;
    }

    [Route(HttpVerbs.Post, "/guider/start")]
    public Task Start() => Run<GuidingRequest>(request => guider.Start(request.Calibrate.Value));

    [Route(HttpVerbs.Post, "/guider/stop")]
    public Task Stop() => Run(guider.StopAsync);

    [Route(HttpVerbs.Get, "/guider/graph")]
    public Task Graph() => V3Http.SendJson(HttpContext, ContractJson.Serialize(guider.Graph()));

    [Route(HttpVerbs.Post, "/guider/clear-graph")]
    public Task ClearGraph() => Run(guider.ClearGraph);

    [Route(HttpVerbs.Get, "/guider/history")]
    public Task History() => V3Http.SendJson(HttpContext, ContractJson.Serialize(guider.History(V3Http.After(HttpContext))));
}
