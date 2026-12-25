using System;
using NINA.Core.Interfaces;
using NINA.Equipment.Equipment.MyGuider;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>The <c>guider</c> topic.</summary>
internal sealed class GuiderTopic(GuiderInfo info, string state, GuiderTopic.GuideStep lastStep) : DeviceTopic(info, info.SupportedActions)
{
    /// <summary>
    /// What the guider is doing, in its own words. Null and therefore left out unless connected: NINA holds a guider
    /// before it is connected, and one that was lost may still say "Guiding".
    /// </summary>
    public string State { get; } = info.Connected ? state : null;
    public double PixelScale { get; } = info.PixelScale;

    /// <summary>NINA's own object: it cannot change, every guide step brings a new one.</summary>
    public RMSError RMSError { get; } = info.Connected ? info.RMSError : null;
    public GuideStep LastGuideStep { get; } = info.Connected ? lastStep : null;
    public bool CanClearCalibration { get; } = info.CanClearCalibration;
    public bool CanSetShiftRate { get; } = info.CanSetShiftRate;
    public bool CanGetLockPosition { get; } = info.CanGetLockPosition;

    internal sealed record GuideStep(double RADistanceRaw, double DECDistanceRaw, double RADuration, double DECDuration);
}

/// <summary>
/// Feeds the <c>guider</c> topic. NINA does not poll guiders: the mediator reports connecting, disconnecting and every
/// guide step, but not that guiding was paused, stopped or lost its star. Only the guider itself tells that.
/// </summary>
internal sealed class GuiderSource : TopicSource<GuiderInfo>, IGuiderConsumer
{
    private readonly IGuiderMediator guider;
    private readonly PropertyWatch guiderState;
    private volatile GuiderTopic.GuideStep lastStep;
    private bool receivesSteps;

    public GuiderSource(IGuiderMediator guider, LiveState state, Action<string> logWarning) : base("guider", state, logWarning)
    {
        this.guider = guider;
        guiderState = new PropertyWatch(nameof(IGuider.State), Refresh);
    }

    protected override void Register() => guider.RegisterConsumer(this);

    protected override void Unregister()
    {
        guider.RemoveConsumer(this);
        guiderState.Follow(null);
        if (receivesSteps) guider.GuideEvent -= OnGuideStep;
    }

    protected override object Read(GuiderInfo info)
    {
        // Not in Register: the mediator throws here as long as NINA has not created its guider part, and its first
        // report shows that it has.
        if (!receivesSteps)
        {
            guider.GuideEvent += OnGuideStep;
            receivesSteps = true;
        }

        // NINA holds the selected guider from the moment it starts connecting and drops it when disconnecting.
        var device = guider.GetDevice() as IGuider;
        guiderState.Follow(device);
        if (!info.Connected) lastStep = null;
        return new GuiderTopic(info, device?.State, lastStep);
    }

    /// <summary>NINA reports the guider right after this, with the RMS error that includes the step.</summary>
    private void OnGuideStep(object sender, IGuideStep step) =>
        lastStep = new GuiderTopic.GuideStep(step.RADistanceRaw, step.DECDistanceRaw, step.RADuration, step.DECDuration);
}
