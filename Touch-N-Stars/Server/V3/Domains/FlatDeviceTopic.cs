using System;
using NINA.Equipment.Equipment.MyFlatDevice;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>The <c>flatdevice</c> topic.</summary>
internal sealed class FlatDeviceTopic(FlatDeviceInfo info) : DeviceTopic(info, info.SupportedActions)
{
    public CoverState CoverState { get; } = info.CoverState;
    public string LocalizedCoverState { get; } = info.LocalizedCoverState;
    public bool LightOn { get; } = info.LightOn;
    public string LocalizedLightOnState { get; } = info.LocalizedLightOnState;
    public int Brightness { get; } = info.Brightness;
    public int MinBrightness { get; } = info.MinBrightness;
    public int MaxBrightness { get; } = info.MaxBrightness;
    public bool SupportsOpenClose { get; } = info.SupportsOpenClose;
    public bool SupportsOnOff { get; } = info.SupportsOnOff;
}

/// <summary>Feeds the <c>flatdevice</c> topic.</summary>
internal sealed class FlatDeviceSource(IFlatDeviceMediator flatDevice, LiveState state, Action<string> logWarning)
    : TopicSource<FlatDeviceInfo>("flatdevice", state, logWarning), IFlatDeviceConsumer
{
    protected override void Register() => flatDevice.RegisterConsumer(this);

    protected override void Unregister() => flatDevice.RemoveConsumer(this);

    protected override object Read(FlatDeviceInfo info) => new FlatDeviceTopic(info);
}
