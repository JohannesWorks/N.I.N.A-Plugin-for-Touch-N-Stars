using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3;

internal sealed record StartSequenceRequest : CommandRequest
{
    [JsonPropertyName("skipValidation")] public bool? SkipValidation { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(SkipValidation, "skipValidation");
    }
}

internal sealed record SkipRequest : CommandRequest
{
    [JsonPropertyName("to")] public string To { get; init; }

    public override void Check()
    {
        base.Check();
        if (To is not ("next" or "end")) throw HttpException.BadRequest("to has to be next or end");
    }
}

/// <summary>Either the name of a file or the content of one.</summary>
internal sealed record LoadSequenceRequest : CommandRequest
{
    [JsonPropertyName("name")] public string Name { get; init; }
    [JsonPropertyName("content")] public JsonElement? Content { get; init; }

    public override void Check()
    {
        base.Check();
        if (Content is null) V3Http.Require(Name, "name or a content");
        else if (Name != null) throw HttpException.BadRequest("The body needs either a name or a content, not both");
        else if (Content.Value.ValueKind != JsonValueKind.Object) throw HttpException.BadRequest("content has to be an object");
    }
}

internal sealed record TargetRequest : PositionRequest
{
    [JsonPropertyName("index")] public int? Index { get; init; }
    [JsonPropertyName("name")] public string Name { get; init; }
    [JsonPropertyName("positionAngle")] public double? PositionAngle { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Index, "index", 0, int.MaxValue);
        V3Http.Require(Name, "name");
        V3Http.Require(PositionAngle, "positionAngle", 0, 360);
    }
}

public sealed class SequenceCommandController : CommandController
{
    /// <summary>A sequence of a whole season with its templates; the usual ones have some 100 KB.</summary>
    private const int MaximumSequence = 16 * 1024 * 1024;

    private readonly SequenceCommands sequence;

    internal SequenceCommandController(SequenceCommands sequence, RequestLog requests) : base(requests)
    {
        this.sequence = sequence;
    }

    [Route(HttpVerbs.Post, "/sequence/start")]
    public Task Start() => Run<StartSequenceRequest>(request => sequence.StartAsync(request.SkipValidation.Value));

    [Route(HttpVerbs.Post, "/sequence/stop")]
    public Task Stop() => Run(sequence.Stop);

    [Route(HttpVerbs.Post, "/sequence/skip")]
    public Task Skip() => Run<SkipRequest>(request => sequence.SkipAsync(request.To == "end"));

    [Route(HttpVerbs.Post, "/sequence/reset")]
    public Task Reset() => Run(sequence.ResetAsync);

    [Route(HttpVerbs.Get, "/sequence/available")]
    public Task Available() => V3Http.SendJson(HttpContext, ContractJson.Serialize(sequence.Available()));

    [Route(HttpVerbs.Post, "/sequence/load")]
    public Task Load() => Run<LoadSequenceRequest>(request => request.Content is { } content
        ? sequence.LoadContentAsync(content.GetRawText())
        : sequence.LoadFileAsync(request.Name), MaximumSequence);

    [Route(HttpVerbs.Put, "/sequence/target")]
    public Task SetTarget() => Run<TargetRequest>(request =>
        sequence.SetTargetAsync(request.Index.Value, request.Name, request.ToCoordinates(), request.PositionAngle.Value));
}
