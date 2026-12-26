using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using NINA.Astrometry;
using NINA.Core.Enum;
using NINA.Equipment.Interfaces;

namespace TouchNStars.Tests.V3;

/// <summary>A mount with its driver and what NINA does with it. It stands, is unparked and reaches every target at once unless told otherwise.</summary>
internal sealed class FakeMount
{
    private readonly FakeRig rig;

    public FakeMount(FakeRig rig)
    {
        this.rig = rig;
        rig.Mount.Info.AtPark = rig.Mount.Info.AtHome = rig.Mount.Info.Slewing = false;
        rig.Mount.Info.TargetCoordinates = null;
        rig.Mount.Driver = InterfaceFake.Create<ITelescope>((method, _) =>
        {
            switch (method.Name)
            {
                case "get_Slewing": return Slewing();
                case "get_AtPark": return Parked;
                case "get_AtHome": return AtHome;
                case "get_TrackingEnabled": return Tracking;
                case "get_TrackingMode": return TrackingMode;
                case "get_TargetCoordinates": return Target;
                case "get_Id": return "Mount.Simulator";
                case "Setpark": Calls.Enqueue("set park"); return null;
                default: return null;
            }
        });
        rig.Mount.Command = Command;
        Slewing = () => Moving;
    }

    /// <summary>What NINA was told, in this order.</summary>
    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>What begins or ends a movement; without the axis stops that follow an abort.</summary>
    public string[] Movements => Calls.Where(call => !call.StartsWith("axis")).ToArray();

    public bool Moving { get; set; }
    public bool Parked { get; set; }
    public bool AtHome { get; set; }
    public bool Tracking { get; set; } = true;
    public TrackingMode TrackingMode { get; set; } = TrackingMode.Lunar;

    /// <summary>When the driver tells a new mode; null for never.</summary>
    public TimeSpan? TracksAfter { get; set; } = TimeSpan.Zero;
    public Coordinates? Target { get; set; }
    public Coordinates Position { get; set; } = FakeRig.Position(0, 0);

    /// <summary>What the driver answers when it is asked whether it moves.</summary>
    public Func<bool> Slewing { get; set; }

    /// <summary>What the driver does until the movement is over; null for at once. The movement has begun by then.</summary>
    public Func<CancellationToken, Task>? Travel { get; set; }

    /// <summary>How long a sync takes.</summary>
    public Task Syncing { get; set; } = Task.CompletedTask;

    /// <summary>NINA's answer at the end.</summary>
    public bool Answer { get; set; } = true;

    /// <summary>Whether the mount gets where it was sent.</summary>
    public bool Arrives { get; set; } = true;

    public Action WhenAborted { get; set; } = () => { };

    private object? Command(MethodInfo method, object?[]? args)
    {
        switch (method.Name)
        {
            case "SlewToCoordinatesAsync" when args![0] is Coordinates target:
                Calls.Enqueue(string.Create(CultureInfo.InvariantCulture, $"slew {target.RADegrees:0.###} {target.Dec:0.###} {target.Epoch}"));
                Target = target;
                return Move((CancellationToken)args[1]!, () => Position = target);
            case "ParkTelescope":
                Calls.Enqueue("park");
                return Move((CancellationToken)args![1]!, () => { Parked = rig.Mount.Info.CanPark; Tracking = false; });
            case "UnparkTelescope":
                Calls.Enqueue("unpark");
                return Move((CancellationToken)args![1]!, () => Parked = false);
            case "FindHome":
                Calls.Enqueue("home");
                return Move((CancellationToken)args![1]!, () => AtHome = true);
            case "StopSlew":
                Calls.Enqueue("abort");
                Moving = false;
                WhenAborted();
                return null;
            case "MoveAxis": Calls.Enqueue($"axis {args![0]} {args[1]}"); return null;
            case "GetCurrentPosition": return Position;
            case "SetTrackingMode":
                Calls.Enqueue($"tracking {args![0]}");
                if (TracksAfter is { } after) _ = Task.Delay(after).ContinueWith(_ => TrackingMode = (TrackingMode)args[0]!);
                return Answer;
            case "Sync":
                var place = (Coordinates)args![0]!;
                Calls.Enqueue(string.Create(CultureInfo.InvariantCulture, $"sync {place.RADegrees:0.###} {place.Dec:0.###} {place.Epoch}"));
                return Sync();
            default: return null;
        }
    }

    private async Task<bool> Sync()
    {
        await Syncing;
        return Answer;
    }

    private async Task<bool> Move(CancellationToken token, Action arrive)
    {
        Moving = true;
        try
        {
            if (Travel != null) await Travel(token);
            if (Arrives) arrive();
            Moving = false;
            return Answer;
        }
        finally
        {
            Target = null;
        }
    }

    public static TaskCompletionSource Endless => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
