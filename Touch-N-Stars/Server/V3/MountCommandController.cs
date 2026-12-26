using System;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using NINA.Astrometry;
using NINA.Equipment.Interfaces;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3;

/// <summary>A place on the sky for the epoch J2000, both in degrees.</summary>
internal record PositionRequest : CommandRequest
{
    [JsonPropertyName("rightAscension")] public double? RightAscension { get; init; }
    [JsonPropertyName("declination")] public double? Declination { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(RightAscension, "rightAscension", 0, 360);
        V3Http.Require(Declination, "declination", -90, 90);
    }

    public Coordinates ToCoordinates() => new(Angle.ByDegree(RightAscension.Value % 360), Angle.ByDegree(Declination.Value), Epoch.J2000);
}

internal sealed record SlewRequest : PositionRequest
{
    [JsonPropertyName("center")] public bool? Center { get; init; }
    [JsonPropertyName("positionAngle")] public double? PositionAngle { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Center, "center");
        if (PositionAngle == null) return;
        V3Http.Require(PositionAngle, "positionAngle", 0, 360);
        // NINA has no other way: the angle comes from a plate solve
        if (Center == false) throw HttpException.BadRequest("A positionAngle needs center to be true");
    }
}

internal sealed record TrackingRequest : CommandRequest
{
    [JsonPropertyName("mode")] public string Mode { get; init; }

    public TrackingMode Value => Mode switch
    {
        "Sidereal" => TrackingMode.Sidereal,
        "Lunar" => TrackingMode.Lunar,
        "Solar" => TrackingMode.Solar,
        "King" => TrackingMode.King,
        "Stopped" => TrackingMode.Stopped,
        _ => throw HttpException.BadRequest("mode has to be Sidereal, Lunar, Solar, King or Stopped")
    };

    public override void Check()
    {
        base.Check();
        _ = Value;
    }
}

public sealed class MountCommandController : CommandController
{
    private readonly MountCommands mount;

    internal MountCommandController(MountCommands mount, RequestLog requests) : base(requests)
    {
        this.mount = mount;
    }

    [Route(HttpVerbs.Post, "/mount/slew")]
    public Task Slew() => Run<SlewRequest>(request => mount.Slew(request.ToCoordinates(), request.Center.Value, request.PositionAngle));

    [Route(HttpVerbs.Post, "/mount/stop")]
    public Task Stop() => Run(mount.StopAsync);

    [Route(HttpVerbs.Post, "/mount/park")]
    public Task Park() => Run(mount.Park);

    [Route(HttpVerbs.Post, "/mount/unpark")]
    public Task Unpark() => Run(mount.Unpark);

    [Route(HttpVerbs.Post, "/mount/home")]
    public Task Home() => Run(mount.Home);

    [Route(HttpVerbs.Put, "/mount/tracking")]
    public Task Tracking() => Run<TrackingRequest>(request => mount.SetTrackingAsync(request.Value));

    [Route(HttpVerbs.Post, "/mount/set-park-position")]
    public Task SetParkPosition() => Run(mount.SetParkPositionAsync);

    [Route(HttpVerbs.Post, "/mount/sync")]
    public Task Sync() => Run<PositionRequest>(request => mount.SyncAsync(request.ToCoordinates()));
}
