using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using EmbedIO.WebApi;
using NINA.Core.Utility;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3;

/// <summary>What <c>GET /application</c> answers.</summary>
internal sealed record ApplicationInfo(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("startedAt")] DateTime StartedAt,
    [property: JsonPropertyName("time")] DateTime Time);

internal sealed record PluginList([property: JsonPropertyName("plugins")] IReadOnlyList<string> Plugins);

internal sealed record EventList(
    [property: JsonPropertyName("session")] string Session,
    [property: JsonPropertyName("events")] IReadOnlyList<RigEvent> Events);

/// <summary>NINA itself, and what has happened since it was started.</summary>
public class ApplicationController : WebApiController
{
    private readonly RigRecorder recorder;
    private readonly string session;

    internal ApplicationController(RigRecorder recorder, string session)
    {
        this.recorder = recorder;
        this.session = session;
    }

    [Route(HttpVerbs.Get, "/application")]
    public Task Info() => V3Http.SendJson(HttpContext, ContractJson.Serialize(
        new ApplicationInfo(CoreUtil.Version, CoreUtil.ApplicationStartDate, DateTime.UtcNow)));

    /// <summary>NINA has no list for plugins, but one folder for each, next to that of this one.</summary>
    [Route(HttpVerbs.Get, "/application/plugins")]
    public Task Plugins()
    {
        DirectoryInfo plugins = Directory.GetParent(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location));
        return V3Http.SendJson(HttpContext, ContractJson.Serialize(new PluginList(plugins.GetDirectories().Select(folder => folder.Name).Order().ToArray())));
    }

    [Route(HttpVerbs.Get, "/application/events")]
    public Task Events() => V3Http.SendJson(HttpContext, ContractJson.Serialize(new EventList(session, recorder.Events.After(V3Http.After(HttpContext)).Entries)));
}
