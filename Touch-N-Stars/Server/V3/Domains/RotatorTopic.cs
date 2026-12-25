using System;
using NINA.Equipment.Equipment.MyRotator;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>The <c>rotator</c> topic.</summary>
internal sealed class RotatorTopic(RotatorInfo info) : DeviceTopic(info, info.SupportedActions)
{
    public bool CanReverse { get; } = info.CanReverse;
    public bool Reverse { get; } = info.Reverse;
    public float MechanicalPosition { get; } = info.MechanicalPosition;
    public float Position { get; } = info.Position;
    public float StepSize { get; } = info.StepSize;
    public bool IsMoving { get; } = info.IsMoving;
    public bool Synced { get; } = info.Synced;
}

/// <summary>Feeds the <c>rotator</c> topic.</summary>
internal sealed class RotatorSource(IRotatorMediator rotator, LiveState state, Action<string> logWarning)
    : TopicSource<RotatorInfo>("rotator", state, logWarning), IRotatorConsumer
{
    protected override void Register() => rotator.RegisterConsumer(this);

    protected override void Unregister() => rotator.RemoveConsumer(this);

    protected override object Read(RotatorInfo info) => new RotatorTopic(info);
}
