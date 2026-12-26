using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using NINA.Equipment.Interfaces;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3;

internal sealed record FilterRequest : CommandRequest
{
    [JsonPropertyName("filter")] public int? Filter { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Filter, "filter", 0, short.MaxValue);
    }
}

internal sealed record FocuserMoveRequest : CommandRequest
{
    [JsonPropertyName("position")] public int? Position { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Position, "position", 0, int.MaxValue);
    }
}

internal sealed record MaxStepRequest : CommandRequest
{
    [JsonPropertyName("maxStep")] public int? MaxStep { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(MaxStep, "maxStep", 1, int.MaxValue);
    }
}

internal sealed record RotatorMoveRequest : CommandRequest
{
    [JsonPropertyName("position")] public double? Position { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Position, "position", -360, 360);
    }
}

internal sealed record DomeSlewRequest : CommandRequest
{
    [JsonPropertyName("azimuth")] public double? Azimuth { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Azimuth, "azimuth", 0, 360);
    }
}

internal sealed record SwitchRequest : CommandRequest
{
    [JsonPropertyName("id")] public int? Id { get; init; }
    [JsonPropertyName("value")] public double? Value { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Id, "id", short.MinValue, short.MaxValue);
        V3Http.Require(Value, "value", double.MinValue, double.MaxValue);
    }
}

public sealed class FilterWheelController : CommandController
{
    private readonly FilterWheelCommands filterWheel;
    private readonly DriverExtras extras;
    private readonly Func<IDevice> device;

    internal FilterWheelController(FilterWheelCommands filterWheel, DriverExtras extras, Func<IDevice> device, RequestLog requests) : base(requests)
    {
        this.filterWheel = filterWheel;
        this.extras = extras;
        this.device = device;
    }

    [Route(HttpVerbs.Post, "/filterwheel/change-filter")]
    public Task ChangeFilter() => Run<FilterRequest>(request => filterWheel.ChangeFilter(request.Filter.Value));

    [Route(HttpVerbs.Post, "/filterwheel/add-filter")]
    public Task AddFilter() => Run(filterWheel.AddFilter);

    [Route(HttpVerbs.Post, "/filterwheel/remove-filter")]
    public Task RemoveFilter() => Run<FilterRequest>(request => filterWheel.RemoveFilter(request.Filter.Value));

    [Route(HttpVerbs.Post, "/filterwheel/calibrate")]
    public Task Calibrate() => Run(() => extras.ExecuteAsync("filterwheel", device, "Calibrate"));
}

public sealed class FocuserController : CommandController
{
    private readonly FocuserCommands focuser;
    private readonly DriverExtras extras;
    private readonly Func<IDevice> device;

    internal FocuserController(FocuserCommands focuser, DriverExtras extras, Func<IDevice> device, RequestLog requests) : base(requests)
    {
        this.focuser = focuser;
        this.extras = extras;
        this.device = device;
    }

    [Route(HttpVerbs.Post, "/focuser/move")]
    public Task Move() => Run<FocuserMoveRequest>(request => focuser.Move(request.Position.Value));

    [Route(HttpVerbs.Post, "/focuser/stop")]
    public Task Stop() => Run(focuser.StopAsync);

    [Route(HttpVerbs.Post, "/focuser/autofocus")]
    public Task Autofocus() => Run(focuser.StartAutofocus);

    [Route(HttpVerbs.Get, "/focuser/last-report")]
    public async Task LastReport() => await V3Http.SendResult(HttpContext, await focuser.ReadLastReportAsync());

    [Route(HttpVerbs.Put, "/focuser/reverse")]
    public Task Reverse() => Run<EnabledRequest>(request => focuser.SetReverseAsync(request.Enabled.Value));

    [Route(HttpVerbs.Put, "/focuser/max-step")]
    public Task MaxStep() => Run<MaxStepRequest>(request => focuser.SetMaxStepAsync(request.MaxStep.Value));

    /// <summary>What a stalled focuser needs, so not kept from it by the move that hangs.</summary>
    [Route(HttpVerbs.Post, "/focuser/clear-stall")]
    public Task ClearStall() => Run(() => extras.ExecuteAsync("focuser", device, "ClearStall", whileMoving: true));

    [Route(HttpVerbs.Post, "/focuser/reset-position")]
    public Task ResetPosition() => Run(() => extras.ExecuteAsync("focuser", device, "ResetPosition"));
}

public sealed class RotatorController : CommandController
{
    private readonly RotatorCommands rotator;
    private readonly DriverExtras extras;
    private readonly Func<IDevice> device;

    internal RotatorController(RotatorCommands rotator, DriverExtras extras, Func<IDevice> device, RequestLog requests) : base(requests)
    {
        this.rotator = rotator;
        this.extras = extras;
        this.device = device;
    }

    [Route(HttpVerbs.Post, "/rotator/move")]
    public Task Move() => Run<RotatorMoveRequest>(request => rotator.Move((float)request.Position.Value));

    [Route(HttpVerbs.Post, "/rotator/move-mechanical")]
    public Task MoveMechanical() => Run<RotatorMoveRequest>(request => rotator.MoveMechanical((float)request.Position.Value));

    [Route(HttpVerbs.Post, "/rotator/stop")]
    public Task Stop() => Run(rotator.StopAsync);

    [Route(HttpVerbs.Put, "/rotator/reverse")]
    public Task Reverse() => Run<EnabledRequest>(request => rotator.SetReverseAsync(request.Enabled.Value));

    [Route(HttpVerbs.Post, "/rotator/reset-position")]
    public Task ResetPosition() => Run(() => extras.ExecuteAsync("rotator", device, "ResetPosition"));
}

public sealed class DomeController : CommandController
{
    private readonly DomeCommands dome;

    internal DomeController(DomeCommands dome, RequestLog requests) : base(requests)
    {
        this.dome = dome;
    }

    [Route(HttpVerbs.Post, "/dome/open")]
    public Task Open() => Run(dome.Open);

    [Route(HttpVerbs.Post, "/dome/close")]
    public Task Close() => Run(dome.Close);

    [Route(HttpVerbs.Post, "/dome/slew")]
    public Task Slew() => Run<DomeSlewRequest>(request => dome.Slew(request.Azimuth.Value));

    [Route(HttpVerbs.Post, "/dome/park")]
    public Task Park() => Run(dome.Park);

    [Route(HttpVerbs.Post, "/dome/home")]
    public Task Home() => Run(dome.Home);

    [Route(HttpVerbs.Post, "/dome/sync")]
    public Task Sync() => Run(dome.Sync);

    [Route(HttpVerbs.Put, "/dome/following")]
    public Task Follow() => Run<EnabledRequest>(request => dome.Follow(request.Enabled.Value));

    [Route(HttpVerbs.Post, "/dome/stop")]
    public Task Stop() => Run(dome.StopAsync);
}

public sealed class SwitchController : CommandController
{
    private readonly SwitchCommands switches;

    internal SwitchController(SwitchCommands switches, RequestLog requests) : base(requests)
    {
        this.switches = switches;
    }

    [Route(HttpVerbs.Put, "/switch/value")]
    public Task Set() => Run<SwitchRequest>(request => switches.Set(request.Id.Value, request.Value.Value));
}
