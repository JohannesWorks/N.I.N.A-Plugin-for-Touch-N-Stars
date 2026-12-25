using System;
using NINA.Equipment.Equipment.MySafetyMonitor;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>The <c>safetymonitor</c> topic.</summary>
internal sealed class SafetyMonitorTopic(SafetyMonitorInfo info) : DeviceTopic(info, info.SupportedActions)
{
    public bool IsSafe { get; } = info.IsSafe;
}

/// <summary>Feeds the <c>safetymonitor</c> topic.</summary>
internal sealed class SafetyMonitorSource(ISafetyMonitorMediator safetyMonitor, LiveState state, Action<string> logWarning)
    : TopicSource<SafetyMonitorInfo>("safetymonitor", state, logWarning), ISafetyMonitorConsumer
{
    protected override void Register() => safetyMonitor.RegisterConsumer(this);

    protected override void Unregister() => safetyMonitor.RemoveConsumer(this);

    protected override object Read(SafetyMonitorInfo info) => new SafetyMonitorTopic(info);
}
