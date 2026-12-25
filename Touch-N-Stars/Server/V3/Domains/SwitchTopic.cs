using System;
using System.Collections.Generic;
using System.Linq;
using NINA.Equipment.Equipment.MySwitch;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// The <c>switch</c> topic. NINA's switches are live objects, but they keep what the last poll returned; reading them
/// does not ask the device.
/// </summary>
internal sealed class SwitchTopic(SwitchInfo info) : DeviceTopic(info, info.SupportedActions)
{
    public IReadOnlyList<WritableSwitch> WritableSwitches { get; } = info.WritableSwitches?.ToArray().Select(s => new WritableSwitch(s)).ToArray();
    public IReadOnlyList<ReadonlySwitch> ReadonlySwitches { get; } = info.ReadonlySwitches?.ToArray().Select(s => new ReadonlySwitch(s)).ToArray();

    internal class ReadonlySwitch(ISwitch source)
    {
        public short Id { get; } = source.Id;
        public string Name { get; } = source.Name;
        public string Description { get; } = source.Description;
        public double Value { get; } = source.Value;
    }

    internal sealed class WritableSwitch(IWritableSwitch source) : ReadonlySwitch(source)
    {
        public double Minimum { get; } = source.Minimum;
        public double Maximum { get; } = source.Maximum;
        public double StepSize { get; } = source.StepSize;
        public double TargetValue { get; } = source.TargetValue;
    }
}

/// <summary>Feeds the <c>switch</c> topic.</summary>
internal sealed class SwitchSource(ISwitchMediator switches, LiveState state, Action<string> logWarning)
    : TopicSource<SwitchInfo>("switch", state, logWarning), ISwitchConsumer
{
    protected override void Register() => switches.RegisterConsumer(this);

    protected override void Unregister() => switches.RemoveConsumer(this);

    protected override object Read(SwitchInfo info) => new SwitchTopic(info);
}
