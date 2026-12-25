using System;
using NINA.Equipment.Equipment.MyDome;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>The <c>dome</c> topic.</summary>
internal sealed class DomeTopic(DomeInfo info, IDomeFollower follower) : DeviceTopic(info, info.SupportedActions)
{
    public ShutterState ShutterStatus { get; } = info.ShutterStatus;
    public double Azimuth { get; } = info.Azimuth;
    public string AzimuthDMS { get; } = info.AzimuthDMS;
    public bool Slewing { get; } = info.Slewing;
    public bool AtPark { get; } = info.AtPark;
    public bool AtHome { get; } = info.AtHome;

    public bool CanSetShutter { get; } = info.CanSetShutter;
    public bool CanSetPark { get; } = info.CanSetPark;
    public bool CanSetAzimuth { get; } = info.CanSetAzimuth;
    public bool CanSyncAzimuth { get; } = info.CanSyncAzimuth;
    public bool CanPark { get; } = info.CanPark;
    public bool CanFindHome { get; } = info.CanFindHome;
    public bool DriverCanFollow { get; } = info.DriverCanFollow;
    public bool DriverFollowing { get; } = info.DriverFollowing;

    // The ninaAPI forgets to copy these and what is derived from them; here they are the real values.
    public double Altitude { get; } = info.Altitude;
    public string AltitudeDMS { get; } = info.AltitudeDMS;
    public bool ApplicationFollowing { get; } = info.ApplicationFollowing;
    public string FollowingType { get; } = info.FollowingType;

    // From NINA's dome follower, not from the dome
    public bool IsFollowing { get; } = follower.IsFollowing;
    public bool IsSynchronized { get; } = follower.IsSynchronized;
}

/// <summary>Feeds the <c>dome</c> topic. The follower also changes on its own, e.g. after the dome was disconnected.</summary>
internal sealed class DomeSource(IDomeMediator dome, IDomeFollower follower, LiveState state, Action<string> logWarning)
    : TopicSource<DomeInfo>("dome", state, logWarning), IDomeConsumer
{
    protected override void Register()
    {
        follower.PropertyChanged += OnFollowerChanged;
        dome.RegisterConsumer(this);
    }

    protected override void Unregister()
    {
        dome.RemoveConsumer(this);
        follower.PropertyChanged -= OnFollowerChanged;
    }

    protected override object Read(DomeInfo info) => new DomeTopic(info, follower);

    private void OnFollowerChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e) => Refresh();
}
