using System;
using System.Linq;
using NINA.Core.Enum;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces;
using NINA.INDI;
using NINA.INDI.Devices;
using NINA.INDI.Enums;
using NINA.INDI.Protocol;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Platform;

/// <summary>
/// Manual slewing at the rate chosen on the mount. INDI and OnStepX mounts are moved past NINA, whose MoveAxis turns a
/// rate in degrees per second into a step of the mount and so overwrites the chosen one.
/// </summary>
internal sealed class PinsMount(Mediators nina) : MediatorMount(nina.Telescope)
{
    public override bool TakesRate => false;

    private static INDITelescope Indi => INDIClient.Instance.GetRegisteredDevice<INDITelescope>();

    public override void Move(MountAxis axis, int sign, double? rate)
    {
        if (Device is OnStepXTelescope onStepX) onStepX.MoveAxisDirection(NinaAxis(axis), Reversed(axis, sign));
        else if (Indi is { } indi) indi.MoveAxisDirection(NinaAxis(axis), Reversed(axis, sign));
        else if (Device is ITelescope mount) base.Move(axis, sign, axis == MountAxis.Primary ? mount.PrimaryMovingRate : mount.SecondaryMovingRate);
    }

    public override void Stop(MountAxis axis)
    {
        if (Device is OnStepXTelescope onStepX) onStepX.MoveAxisDirection(NinaAxis(axis), 0);
        else if (Indi is { } indi) Stop(indi, axis);
        else base.Stop(axis);
    }

    /// <summary>NINA does it itself for what goes through it.</summary>
    private int Reversed(MountAxis axis, int sign)
    {
        var settings = nina.Profile.ActiveProfile.TelescopeSettings;
        return (axis == MountAxis.Primary ? settings.PrimaryReversed : settings.SecondaryReversed) ? -sign : sign;
    }

    /// <summary>
    /// PINS sends nothing when its copy of the switches is off already, which it is after a stop that got lost. The state
    /// comes from the driver alone: while it is busy, the driver has not carried out a stop yet.
    /// </summary>
    private static void Stop(INDITelescope mount, MountAxis axis)
    {
        INDISwitchProperty motion = mount.GetSwitchProperty(axis == MountAxis.Primary ? "TELESCOPE_MOTION_WE" : "TELESCOPE_MOTION_NS");
        if (motion is { State: PropertyState.Busy } && motion.Switches.All(s => !s.Value))
        {
            // Not the property itself: an update of the driver could switch a direction on before it is sent
            INDIClient.Instance.SendProperty(new INDISwitchProperty
            {
                DeviceName = motion.DeviceName,
                Name = motion.Name,
                Switches = motion.Switches.Select(s => new INDISwitch { Name = s.Name }).ToList()
            });
        }
        else
        {
            mount.MoveAxisDirection(NinaAxis(axis), 0);
        }
        // PINS only logs a failed send
        if (!INDIClient.Instance.IsConnected) throw new InvalidOperationException("The connection to the INDI server is lost");
    }
}
