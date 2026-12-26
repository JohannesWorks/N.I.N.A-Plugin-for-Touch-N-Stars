using System.Reflection;
using System.Runtime.CompilerServices;
using NINA.Astrometry;
using NINA.Core.Enum;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.WPF.Base.Mediator;
using NINA.WPF.Base.ViewModel.Equipment.Telescope;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Platform;
using TouchNStars.Utility;
using Xunit;

namespace TouchNStars.Tests.V3;

public sealed class MediatorMountTests
{
    private readonly List<string> calls = new();
    private readonly TelescopeInfo info = new() { Connected = true, CanMovePrimaryAxis = true, CanMoveSecondaryAxis = true };
    private readonly ITelescopeMediator telescope;
    private readonly ITelescope device;
    private bool slewing;
    private Coordinates? target;

    public MediatorMountTests()
    {
        device = InterfaceFake.Create<ITelescope>((method, _) => method.Name switch
        {
            "get_Slewing" => slewing,
            "get_TargetCoordinates" => target,
            "get_PrimaryMovingRate" => 3.5,
            "get_SecondaryMovingRate" => 0.5,
            "get_Id" => "mount",
            _ => null
        });
        telescope = InterfaceFake.Create<ITelescopeMediator>((method, args) =>
        {
            if (method.Name == "GetInfo") return info;
            if (method.Name == "GetDevice") return device;
            if (method.Name == "RegisterConsumer") return null;
            calls.Add(FormattableString.Invariant($"{method.Name} {string.Join(" ", args!.Select(arg => FormattableString.Invariant($"{arg}")))}"));
            return null;
        });
    }

    [Fact]
    public void The_mount_of_this_platform_moves_through_NINA_when_nothing_else_is_known_of_it()
    {
        ISlewableMount mount = V3Platform.CreateSlewableMount(MediatorsScope.Create(telescope));
        Assert.Equal(ContractFixtures.Platform == "nina", mount.TakesRate);
        Assert.Equal(mount.TakesRate, V3Platform.Capabilities["manualSlewRate"]);
        double? rate = mount.TakesRate ? 3.5 : null;
        mount.Move(MountAxis.Primary, 1, rate);
        mount.Move(MountAxis.Primary, -1, rate);
        mount.Move(MountAxis.Secondary, 1, mount.TakesRate ? 0.5 : null);
        mount.Stop(MountAxis.Secondary);
        mount.AbortSlew();
        Assert.Equal(["MoveAxis Primary 3.5", "MoveAxis Primary -3.5", "MoveAxis Secondary 0.5", "MoveAxis Secondary 0", "StopSlew "], calls);
    }

    [Fact]
    public void The_status_comes_from_the_info_and_a_target_from_the_device()
    {
        var mount = new MediatorMount(telescope);
        Assert.Equal(new SlewableMountStatus(device, false, null, false, true, true, "mount"), mount.Status);
        target = new Coordinates(Angle.ByHours(1), Angle.ByDegree(2), Epoch.J2000);
        info.AtPark = true;
        info.CanMoveSecondaryAxis = false;
        Assert.Equal(new SlewableMountStatus(device, true, target, false, true, false, "mount"), mount.Status);
        info.Connected = false;
        Assert.Equal(default, mount.Status);
        Assert.False(mount.IsMoving());
        slewing = true;
        Assert.True(mount.IsMoving());
    }

    [Fact]
    public void An_axis_that_cannot_be_moved_is_not_stopped_either()
    {
        info.CanMoveSecondaryAxis = false;
        var mount = new MediatorMount(telescope);
        mount.Stop(MountAxis.Primary);
        mount.Stop(MountAxis.Secondary);
        Assert.Equal(["MoveAxis Primary 0"], calls);
    }

    /// <summary>With NINA's own classes: the mount reads a field that is not part of NINA's interface.</summary>
    [Fact]
    public void A_park_or_a_way_home_of_NINA_is_recognized()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
        var viewModel = (TelescopeVM)RuntimeHelpers.GetUninitializedObject(typeof(TelescopeVM));
        typeof(TelescopeVM).GetField("telescopeInfo", flags)!.SetValue(viewModel, info);
        typeof(TelescopeVM).GetProperty("Telescope", flags)!.SetValue(viewModel, device);
        var mediator = new TelescopeMediator();
        typeof(TelescopeMediator).GetField("handler", flags)!.SetValue(mediator, viewModel);

        var clock = new ManualTimeProvider();
        var mount = new MediatorMount(mediator, clock);
        void Says(bool parksOrHomes) => typeof(TelescopeVM).GetProperty("IsParkingOrHoming", flags)!.SetValue(viewModel, parksOrHomes);
        void Pass(double seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                mediator.Broadcast(info);
            }
        }

        // However long NINA has not said it before
        Pass(30);
        Assert.False(mount.Status.ParksOrHomes);
        Says(true);
        Assert.True(mount.Status.ParksOrHomes);
        info.Slewing = true;
        Pass(30);
        info.Slewing = false;
        Pass(15);
        Assert.True(mount.Status.ParksOrHomes);
        // NINA has forgotten to take it back, which our own movements do not change
        Pass(2);
        Assert.False(mount.Status.ParksOrHomes);
        info.Slewing = true;
        Pass(2);
        Assert.False(mount.Status.ParksOrHomes);
        info.Slewing = false;
        Says(false);
        Pass(1);
        Says(true);
        Assert.True(mount.Status.ParksOrHomes);
        Assert.Equal("mount", mount.Status.DeviceId);
    }

    [Fact]
    public void Nothing_is_left_with_NINA_when_the_plugin_ends()
    {
        new MediatorMount(telescope).Dispose();
        Assert.StartsWith("RemoveConsumer", Assert.Single(calls));
    }
}
