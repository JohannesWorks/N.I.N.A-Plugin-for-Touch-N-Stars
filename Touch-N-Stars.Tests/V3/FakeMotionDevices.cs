using NINA.Equipment.Interfaces;

namespace TouchNStars.Tests.V3;

/// <summary>The driver of a focuser, a rotator or a dome with what the plugin uses of it itself, past NINA.</summary>
internal sealed class FakeMotionDevice
{
    private readonly List<string> calls = new();

    /// <summary>Whether it moves, asked every time.</summary>
    public Func<bool> Moving { get; set; } = () => false;

    /// <summary>Null as long as the driver and NINA agree.</summary>
    public ShutterState? Shutter { get; set; }

    /// <summary>What happens on being told to stop; the place for a driver that throws or hangs.</summary>
    public Action WhenStopped { get; set; } = () => { };
    public bool Reverse { get; set; }

    /// <summary>A driver that only logs that it could not do it.</summary>
    public bool ReverseFails { get; set; }

    public string[] Calls
    {
        get { lock (calls) return calls.ToArray(); }
    }

    private object? Stopped(string call)
    {
        lock (calls) calls.Add(call);
        WhenStopped();
        return null;
    }

    public IFocuser Focuser() => InterfaceFake.Create<IFocuser>((method, _) => method.Name switch
    {
        "get_IsMoving" => Moving(),
        "Halt" => Stopped("Halt"),
        _ => null
    });

    public IRotator Rotator() => InterfaceFake.Create<IRotator>((method, args) =>
    {
        switch (method.Name)
        {
            case "get_IsMoving": return Moving();
            case "Halt": return Stopped("Halt");
            case "get_Reverse": return Reverse;
            case "set_Reverse":
                if (!ReverseFails) Reverse = (bool)args![0]!;
                return null;
            default: return null;
        }
    });

    /// <summary>What happens while somebody reads the shutter.</summary>
    public Action? WhenShutterIsRead { get; set; }

    private ShutterState ReadShutter(Func<ShutterState> known)
    {
        WhenShutterIsRead?.Invoke();
        return Shutter ?? known();
    }

    /// <param name="known">What NINA believes of the shutter.</param>
    public IDome Dome(Func<ShutterState> known) => InterfaceFake.Create<IDome>((method, _) => method.Name switch
    {
        "get_Slewing" => Moving(),
        "get_ShutterStatus" => ReadShutter(known),
        // As that of ASCOM: a task, whatever the driver does
        "StopAll" => Task.Run(() => Stopped("StopAll")),
        _ => null
    });
}
