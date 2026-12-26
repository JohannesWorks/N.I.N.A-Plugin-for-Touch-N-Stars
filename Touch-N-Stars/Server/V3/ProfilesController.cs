using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3;

internal sealed record ProfileValueRequest : CommandRequest
{
    [JsonPropertyName("path")] public string Path { get; init; }
    [JsonPropertyName("value")] public JsonElement Value { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Path, "path");
        if (Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Object or JsonValueKind.Array)
        {
            throw HttpException.BadRequest("The body needs a value: true, false, a number, a text or null");
        }
    }
}

internal sealed record ProfileRequest : CommandRequest
{
    [JsonPropertyName("id")] public string Id { get; init; }

    public Guid Profile => Guid.TryParse(Id, out Guid id) ? id : throw HttpException.BadRequest("id is not that of a profile");

    public override void Check()
    {
        base.Check();
        V3Http.Require(Id, "id");
        _ = Profile;
    }
}

public sealed class ProfilesController : CommandController
{
    private readonly ProfileCommands profiles;

    internal ProfilesController(ProfileCommands profiles, RequestLog requests) : base(requests)
    {
        this.profiles = profiles;
    }

    [Route(HttpVerbs.Get, "/profile")]
    public Task Read() => V3Http.SendJson(HttpContext, ContractJson.Serialize(profiles.Read()));

    [Route(HttpVerbs.Get, "/profile/list")]
    public Task List() => V3Http.SendJson(HttpContext, ContractJson.Serialize(profiles.List()));

    [Route(HttpVerbs.Get, "/profile/horizon")]
    public Task Horizon() => V3Http.SendJson(HttpContext, ContractJson.Serialize(profiles.Horizon()));

    [Route(HttpVerbs.Put, "/profile/value")]
    public Task SetValue() => Run<ProfileValueRequest>(request => profiles.SetValueAsync(request.Path, request.Value));

    [Route(HttpVerbs.Put, "/profile/active")]
    public Task Switch() => Run<ProfileRequest>(request => profiles.Switch(request.Profile));

    [Route(HttpVerbs.Post, "/profile/add")]
    public Task Add() => Run(profiles.AddAsync);

    [Route(HttpVerbs.Post, "/profile/clone")]
    public Task Clone() => Run<ProfileRequest>(request => profiles.CloneAsync(request.Profile));

    /// <summary>Removing twice does no harm, so it needs no request id.</summary>
    [Route(HttpVerbs.Delete, "/profile/{id}")]
    public async Task Remove(string id)
    {
        if (!Guid.TryParse(id, out Guid profile)) throw HttpException.NotFound();
        await V3Http.SendResult(HttpContext, await profiles.RemoveAsync(profile));
    }
}
