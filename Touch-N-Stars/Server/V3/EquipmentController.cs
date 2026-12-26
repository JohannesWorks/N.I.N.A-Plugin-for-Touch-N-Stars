using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using NINA.Equipment.Interfaces;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3;

internal sealed record ConnectRequest : CommandRequest
{
    /// <summary>Left out for the device NINA has chosen.</summary>
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; }

    public override void Check()
    {
        base.Check();
        if (DeviceId != null) V3Http.Require(DeviceId, "deviceId");
    }
}

internal sealed record SettingRequest : CommandRequest
{
    [JsonPropertyName("name")] public string Name { get; init; }
    [JsonPropertyName("value")] public JsonElement Value { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Name, "name");
        if (Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number or JsonValueKind.String))
        {
            throw HttpException.BadRequest("The body needs a value: true, false, a number or a text");
        }
    }
}

/// <summary>What all devices have in common: searching, connecting, and the settings of the driver.</summary>
public sealed class EquipmentController : CommandController
{
    /// <summary>Known everywhere, but not available on every rig.</summary>
    internal const string GuideCamera = "guidecamera";

    internal static readonly CommandResult NoGuideCamera = CommandResult.Failed(501, $"{GuideCamera}.notAvailable", "NINA has no second camera");

    private readonly Connections connections;
    private readonly DriverExtras extras;
    private readonly IReadOnlyDictionary<string, Func<IDevice>> devices;

    /// <param name="devices">The connected device of every topic with settings, null while there is none.</param>
    internal EquipmentController(Connections connections, DriverExtras extras, IReadOnlyDictionary<string, Func<IDevice>> devices, RequestLog requests)
        : base(requests)
    {
        this.connections = connections;
        this.extras = extras;
        this.devices = devices;
    }

    [Route(HttpVerbs.Get, "/{topic}/devices")]
    public Task List(string topic) => IsMissing(topic, out Task answer)
        ? answer
        : V3Http.SendResult(HttpContext, new CommandResult(200, connections.List(topic)));

    [Route(HttpVerbs.Post, "/{topic}/rescan")]
    public Task Rescan(string topic) => IsMissing(topic, out Task answer) ? answer : Run(() => connections.Rescan(topic));

    [Route(HttpVerbs.Post, "/{topic}/connect")]
    public Task Connect(string topic) => IsMissing(topic, out Task answer)
        ? answer
        : Run<ConnectRequest>(request => connections.Connect(topic, request.DeviceId));

    [Route(HttpVerbs.Post, "/{topic}/disconnect")]
    public Task Disconnect(string topic) => IsMissing(topic, out Task answer) ? answer : Run(() => connections.Disconnect(topic));

    [Route(HttpVerbs.Get, "/{topic}/settings")]
    public async Task ReadSettings(string topic)
    {
        if (!DriverExtras.HasSettings(topic)) throw HttpException.NotFound();
        if (IsMissing(topic, out Task answer))
        {
            await answer;
            return;
        }
        await V3Http.SendResult(HttpContext, await extras.ReadAsync(topic, devices[topic]));
    }

    [Route(HttpVerbs.Put, "/{topic}/settings")]
    public Task WriteSetting(string topic)
    {
        if (!DriverExtras.HasSettings(topic)) throw HttpException.NotFound();
        if (IsMissing(topic, out Task answer)) return answer;
        return Run<SettingRequest>(request => extras.WriteAsync(topic, devices[topic], request.Name, request.Value));
    }

    private bool IsMissing(string topic, out Task answer)
    {
        answer = null;
        if (connections.Has(topic)) return false;
        if (topic != GuideCamera) throw HttpException.NotFound();
        answer = V3Http.SendResult(HttpContext, NoGuideCamera);
        return true;
    }
}
