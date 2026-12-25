using System;
using NINA.Equipment.Equipment.MyFocuser;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Platform;

namespace TouchNStars.Server.V3.Domains;

/// <summary>The fields only the focusers of PINS have.</summary>
internal sealed record PinsFocuserFields(bool CanReverse, bool Reverse, bool CanSetMaxStep, int MaxStep);

/// <summary>The <c>focuser</c> topic.</summary>
internal sealed class FocuserTopic(FocuserInfo info, PinsFocuserFields pins) : DeviceTopic(info, info.SupportedActions)
{
    public int Position { get; } = info.Position;
    public double StepSize { get; } = info.StepSize;
    public double Temperature { get; } = info.Temperature;
    public bool IsMoving { get; } = info.IsMoving;
    public bool IsSettling { get; } = info.IsSettling;
    public bool TempComp { get; } = info.TempComp;
    public bool TempCompAvailable { get; } = info.TempCompAvailable;

    // Null and therefore left out on NINA
    public bool? CanReverse { get; } = pins?.CanReverse;
    public bool? Reverse { get; } = pins?.Reverse;
    public bool? CanSetMaxStep { get; } = pins?.CanSetMaxStep;
    public int? MaxStep { get; } = pins?.MaxStep;
}

/// <summary>Feeds the <c>focuser</c> topic.</summary>
internal sealed class FocuserSource(IFocuserMediator focuser, LiveState state, Action<string> logWarning)
    : TopicSource<FocuserInfo>("focuser", state, logWarning), IFocuserConsumer
{
    protected override void Register() => focuser.RegisterConsumer(this);

    protected override void Unregister() => focuser.RemoveConsumer(this);

    protected override object Read(FocuserInfo info) => new FocuserTopic(info, V3Platform.PinsFields(info));

    public void UpdateEndAutoFocusRun(AutoFocusInfo info)
    {
        // Not part of the topic
    }

    public void UpdateUserFocused(FocuserInfo info)
    {
        // Not part of the topic
    }
}
