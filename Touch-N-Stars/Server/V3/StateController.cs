using System.Collections.Generic;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using EmbedIO.WebApi;
using NINA.Core.Utility;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Platform;

namespace TouchNStars.Server.V3;

/// <summary>The application the plugin runs in.</summary>
internal sealed record HostInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version);

/// <summary>What <c>GET /api/v3/info</c> answers.</summary>
internal sealed record InfoResponse(
    [property: JsonPropertyName("contractVersion")] int ContractVersion,
    [property: JsonPropertyName("pluginVersion")] string PluginVersion,
    [property: JsonPropertyName("host")] HostInfo Host,
    [property: JsonPropertyName("capabilities")] IReadOnlyDictionary<string, bool> Capabilities)
{
    /// <summary>0 while the contract is a draft.</summary>
    public const int CurrentContract = 0;

    public static InfoResponse Of(string pluginVersion, IReadOnlyDictionary<string, bool> capabilities) =>
        new(CurrentContract, pluginVersion, new HostInfo(V3Platform.HostName, CoreUtil.Version), capabilities);
}

/// <summary>Contract information and the complete state.</summary>
public class StateController : WebApiController
{
    private static readonly string PluginVersion = Assembly.GetExecutingAssembly().GetName().Version.ToString();

    private readonly LiveState state;

    internal StateController(LiveState state)
    {
        this.state = state;
    }

    [Route(HttpVerbs.Get, "/info")]
    public Task GetInfo() =>
        V3Http.SendJson(HttpContext, ContractJson.Serialize(InfoResponse.Of(PluginVersion, state.Capabilities)));

    [Route(HttpVerbs.Get, "/state")]
    public Task GetState() => V3Http.SendJson(HttpContext, state.GetStateJson());
}
