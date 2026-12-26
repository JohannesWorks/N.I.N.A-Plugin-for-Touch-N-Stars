using System;
using System.Reflection;
using NINA.Core.Enum;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.WPF.Base.ViewModel.Equipment.Telescope;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Platform;

/// <summary>Manual slewing through NINA, which reverses the axes as the profile says and picks the nearest rate the mount has.</summary>
internal class MediatorMount : ISlewableMount, ITelescopeConsumer
{
    /// <summary>NINA forgets to end a way home that had nothing to do. After this long without a movement it is one of those.</summary>
    internal static readonly TimeSpan LeftoverTime = TimeSpan.FromSeconds(15);

    private readonly ITelescopeMediator telescope;
    private readonly TimeProvider time;
    // NINA shows plugins neither a park nor a way home that has begun; without the field they are not recognized
    private readonly FieldInfo viewModel;

    private readonly object gate = new();
    private long? standsSince;
    private bool isLeftover;

    public MediatorMount(ITelescopeMediator telescope, TimeProvider time = null)
    {
        this.telescope = telescope;
        this.time = time ?? TimeProvider.System;
        viewModel = telescope.GetType().GetField("handler", BindingFlags.NonPublic | BindingFlags.Instance);
        telescope.RegisterConsumer(this);
    }

    public void Dispose() => telescope.RemoveConsumer(this);

    // Also while nobody steers, or the first press would not know how long NINA has said so
    public void UpdateDeviceInfo(TelescopeInfo info) => ParksOrHomes(info);

    private bool ParksOrHomes(TelescopeInfo info)
    {
        bool says = viewModel?.GetValue(telescope) is TelescopeVM { IsParkingOrHoming: true };
        lock (gate)
        {
            if (!says)
            {
                standsSince = null;
                isLeftover = false;
            }
            else if (standsSince is not { } since || info is { Slewing: true })
            {
                standsSince = time.GetTimestamp();
            }
            else if (time.GetElapsedTime(since) > LeftoverTime)
            {
                // Until NINA takes it back: our own movements are none of its ways home
                isLeftover = true;
            }
            return says && !isLeftover;
        }
    }

    public virtual bool TakesRate => true;

    protected IDevice Device => telescope.GetDevice();

    public SlewableMountStatus Status
    {
        get
        {
            TelescopeInfo info = telescope.GetInfo();
            if (info is not { Connected: true } || Device is not { } device) return default;
            // The info is as old as NINA's last poll; the device knows at once that NINA has started a slew
            return new SlewableMountStatus(device, info.AtPark, (device as ITelescope)?.TargetCoordinates,
                ParksOrHomes(info), info.CanMovePrimaryAxis, info.CanMoveSecondaryAxis, device.Id);
        }
    }

    public bool IsMoving() => Device is ITelescope { Slewing: true };

    public virtual void Move(MountAxis axis, int sign, double? rate) => telescope.MoveAxis(NinaAxis(axis), sign * rate.Value);

    public virtual void Stop(MountAxis axis)
    {
        // NINA would show a warning for an axis that cannot be moved
        SlewableMountStatus status = Status;
        if (axis == MountAxis.Primary ? status.CanMovePrimary : status.CanMoveSecondary) telescope.MoveAxis(NinaAxis(axis), 0);
    }

    public void AbortSlew() => telescope.StopSlew();

    protected static TelescopeAxes NinaAxis(MountAxis axis) => axis == MountAxis.Primary ? TelescopeAxes.Primary : TelescopeAxes.Secondary;
}
