using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.SDK.TelescopeSDKs.OnStepXSDK;
using NINA.INDI;
using NINA.INDI.Devices;
using NINA.INDI.Enums;
using NINA.Profile.Interfaces;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Platform;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>They replace the INDI client of the process.</summary>
[CollectionDefinition(nameof(PinsMountTests), DisableParallelization = true)]
public sealed class PinsMountCollection;

/// <summary>Manual slewing past NINA, with the real drivers of PINS and what they send to the mount.</summary>
[Collection(nameof(PinsMountTests))]
public sealed class PinsMountTests
{
    private const BindingFlags Internal = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    private static PinsMount Mount(IDevice device, bool primaryReversed, bool secondaryReversed)
    {
        IProfileService profile = Profile(primaryReversed, secondaryReversed);
        var telescope = InterfaceFake.Create<ITelescopeMediator>((method, _) => method.Name switch
        {
            "GetDevice" => device,
            "GetInfo" => new TelescopeInfo { Connected = true, CanMovePrimaryAxis = true, CanMoveSecondaryAxis = true },
            "MoveAxis" => throw new InvalidOperationException("NINA would overwrite the chosen rate"),
            _ => null
        });
        return new PinsMount(MediatorsScope.Create(telescope, profile));
    }

    private static IProfileService Profile(bool primaryReversed, bool secondaryReversed)
    {
        var profile = new NINA.Profile.Profile();
        profile.TelescopeSettings.PrimaryReversed = primaryReversed;
        profile.TelescopeSettings.SecondaryReversed = secondaryReversed;
        profile.TelescopeSettings.SerialPort = "fake";
        profile.TelescopeSettings.TimeSync = false;
        return InterfaceFake.Create<IProfileService>((method, _) => method.Name == "get_ActiveProfile" ? profile : null);
    }

    /// <summary>Axis, sign, reversed axes, and the direction the mount is to take.</summary>
    public static TheoryData<string, int, bool, bool, string> Directions => new()
    {
        { "Primary", 1, false, false, "EAST" },
        { "Primary", -1, false, false, "WEST" },
        { "Secondary", 1, false, false, "NORTH" },
        { "Secondary", -1, false, false, "SOUTH" },
        { "Primary", 1, true, false, "WEST" },
        { "Secondary", 1, true, false, "NORTH" },
        { "Primary", 1, false, true, "EAST" },
        { "Secondary", 1, false, true, "SOUTH" }
    };

    [Theory]
    [MemberData(nameof(Directions))]
    public async Task An_INDI_mount(string axisName, int sign, bool primaryReversed, bool secondaryReversed, string direction)
    {
        var axis = Enum.Parse<MountAxis>(axisName);
        using IndiServer server = await IndiServer.Start();
        PinsMount mount = Mount(InterfaceFake.Create<ITelescope>((_, _) => null), primaryReversed, secondaryReversed);
        string property = axis == MountAxis.Primary ? "TELESCOPE_MOTION_WE" : "TELESCOPE_MOTION_NS";

        mount.Move(axis, sign, null);
        string move = await server.NextCommand();
        Assert.Contains($"name=\"{property}\"", move);
        Assert.Contains($"<oneSwitch name=\"MOTION_{direction}\">On</oneSwitch>", move);
        Assert.Single(move.Split(">On<").Skip(1));

        Task stopping = Task.Run(() =>
        {
            mount.Stop(MountAxis.Primary);
            mount.Stop(MountAxis.Secondary);
        });
        string stop = await server.NextCommand();
        Assert.Contains($"name=\"{property}\"", stop);
        Assert.DoesNotContain(">On<", stop);
        // PINS waits for it since 3.3.0.1074
        (string first, string second) = axis == MountAxis.Primary ? ("MOTION_WEST", "MOTION_EAST") : ("MOTION_NORTH", "MOTION_SOUTH");
        await server.Report(property, PropertyState.Ok, first, second, null);
        await stopping;
        // Nothing for the axis that has not moved
        await server.AssertNoCommand();
    }

    [Fact]
    public async Task An_INDI_mount_is_sent_the_stop_again_until_the_driver_has_carried_it_out()
    {
        using IndiServer server = await IndiServer.Start();
        PinsMount mount = Mount(InterfaceFake.Create<ITelescope>((_, _) => null), false, false);
        mount.Move(MountAxis.Primary, 1, null);
        await server.NextCommand();
        await server.Report("TELESCOPE_MOTION_WE", PropertyState.Busy, "MOTION_WEST", "MOTION_EAST", "MOTION_EAST");
        string? first = null;
        for (int i = 0; i < 3; i++)
        {
            Task stopping = Task.Run(() => mount.Stop(MountAxis.Primary));
            string stop = await server.NextCommand();
            Assert.Equal(first ??= stop, stop);
            Assert.DoesNotContain(">On<", stop);
            // Taken, but the mount still brakes
            await server.Report("TELESCOPE_MOTION_WE", PropertyState.Busy, "MOTION_WEST", "MOTION_EAST", null);
            await stopping;
        }
        await server.Report("TELESCOPE_MOTION_WE", PropertyState.Idle, "MOTION_WEST", "MOTION_EAST", null);
        mount.Stop(MountAxis.Primary);
        await server.AssertNoCommand();
    }

    [Fact]
    public async Task The_stop_is_repeated_while_PINS_still_waits_for_a_silent_INDI_driver()
    {
        using IndiServer server = await IndiServer.Start();
        bool moves = false;
        PinsMount mount = Mount(InterfaceFake.Create<ITelescope>((method, _) => method.Name == "get_Slewing" ? moves : null), false, false);
        using var slew = new ManualSlew(mount, _ => { });
        var client = new SlewClient(() => true, (_, _) => { });
        Assert.Null(slew.Move(client, 1, SlewDirection.East, null));
        await server.NextCommand();
        moves = true;
        await server.Report("TELESCOPE_MOTION_WE", PropertyState.Busy, "MOTION_WEST", "MOTION_EAST", "MOTION_EAST");

        long released = Environment.TickCount64;
        slew.Release(client, 1);
        for (int i = 0; i < 3; i++) Assert.DoesNotContain(">On<", await server.NextCommand());
        // PINS gives up the first one after 5 s
        Assert.InRange(Environment.TickCount64 - released, 1900, 4500);
        moves = false;
        await server.Report("TELESCOPE_MOTION_WE", PropertyState.Idle, "MOTION_WEST", "MOTION_EAST", null);
    }

    [Fact]
    public async Task A_stop_on_a_lost_INDI_connection_is_not_taken()
    {
        using IndiServer server = await IndiServer.Start();
        PinsMount mount = Mount(InterfaceFake.Create<ITelescope>((_, _) => null), false, false);
        mount.Move(MountAxis.Primary, 1, null);
        await server.NextCommand();
        INDIClient.Instance.Disconnect();
        Assert.ThrowsAny<InvalidOperationException>(() => mount.Stop(MountAxis.Primary));
    }

    [Theory]
    [MemberData(nameof(Directions))]
    public async Task An_OnStepX_mount(string axisName, int sign, bool primaryReversed, bool secondaryReversed, string direction)
    {
        var axis = Enum.Parse<MountAxis>(axisName);
        var port = new OnStepXPort();
        using OnStepXTelescope telescope = OnStepX(port);
        Assert.True(await telescope.Connect(CancellationToken.None));
        PinsMount mount = Mount(telescope, primaryReversed, secondaryReversed);
        port.TakeMotionCommands();

        string letter = direction[..1].ToLowerInvariant();
        mount.Move(axis, sign, null);
        Assert.Equal([$":M{letter}#"], port.TakeMotionCommands());
        mount.Stop(MountAxis.Primary);
        mount.Stop(MountAxis.Secondary);
        Assert.Equal([$":Q{letter}#"], port.TakeMotionCommands());
    }

    private static OnStepXTelescope OnStepX(IOnStepXPort port)
    {
        MethodInfo connect = typeof(OnStepXDevice).GetMethod("Connect", Internal, [typeof(OnStepXTransport), typeof(TimeSpan), typeof(TimeSpan)])!;
        Func<string, OnStepXDevice> open = _ => (OnStepXDevice)connect.Invoke(null, [new OnStepXTransport(port), TimeSpan.Zero, TimeSpan.Zero])!;
        return (OnStepXTelescope)typeof(OnStepXTelescope).GetConstructor(Internal, [typeof(IProfileService), typeof(Func<string, OnStepXDevice>)])!
            .Invoke([Profile(false, false), open]);
    }

    /// <summary>A controller that stands, unparked, away from its home position.</summary>
    private sealed class OnStepXPort : IOnStepXPort
    {
        private static readonly Dictionary<string, string?> Replies = new()
        {
            ["\u0006"] = "P", [":GVP#"] = "On-Step#", [":GVN#"] = "10.20a#", [":GVD#"] = "Dec  1 2025#", [":GVT#"] = "11:55:45#",
            [":GU#"] = "nNpEW260#", [":GR#"] = "04:00:15#", [":GD#"] = "+80*00:00#", [":Gm#"] = "W#", [":GX90#"] = "1.00#",
            [":GA#"] = "+48*40:00#", [":GZ#"] = "000*00:01#", [":GS#"] = "22:43:54#", [":GtH#"] = "+48*40:00.000#", [":GgH#"] = "-008*14:00.000#",
            [":GC#"] = "10/09/26#", [":GL#"] = "22:57:00#", [":GG#"] = "-02:00#", [":GX97#"] = "3.5#", [":GX96#"] = "E#", [":Gh#"] = "-10*#",
            [":Go#"] = "85*#", [":GXE9#"] = "60#", [":GXEA#"] = "40#", [":GXTR#"] = "0.00000000#", [":GXTD#"] = "0.00000000#", [":GE#"] = "00#"
        };

        private readonly object gate = new();
        private readonly Queue<char> incoming = new();
        private readonly List<string> written = new();

        public string PortName => "fake";
        public bool IsOpen { get; private set; }
        public void Open() => IsOpen = true;
        public void Close() => IsOpen = false;
        public void Dispose() => Close();

        public void Write(string text)
        {
            lock (gate)
            {
                written.Add(text);
                bool isSilent = text.StartsWith(":M") || text.StartsWith(":Q") || text.StartsWith(":R") || text.StartsWith(":T");
                foreach (char c in Replies.GetValueOrDefault(text) ?? (isSilent ? "" : "0")) incoming.Enqueue(c);
            }
        }

        public int ReadByte(TimeSpan timeout)
        {
            lock (gate) return incoming.TryDequeue(out char c) ? c : -1;
        }

        public void DiscardInBuffer()
        {
            lock (gate) incoming.Clear();
        }

        public string[] TakeMotionCommands()
        {
            lock (gate)
            {
                string[] result = written.Where(text => text.StartsWith(":M") || text.StartsWith(":Q")).ToArray();
                written.Clear();
                return result;
            }
        }
    }

    /// <summary>An indiserver with a mount, and the INDI client of PINS connected to it.</summary>
    private sealed class IndiServer : IDisposable
    {
        private const string Name = "Telescope Simulator";
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
        private static readonly MethodInfo SetInstance = typeof(INDIClient).GetMethod("SetInstanceForTests", Internal)!;

        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private INDIClient client = null!;
        private object? previous;
        private NetworkStream stream = null!;
        private INDITelescope telescope = null!;
        private string received = "";

        public static async Task<IndiServer> Start()
        {
            var server = new IndiServer();
            server.listener.Start();
            int port = ((IPEndPoint)server.listener.LocalEndpoint).Port;
            // The other constructor would start the indiserver of the machine
            server.client = (INDIClient)typeof(INDIClient).GetConstructor(Internal, [typeof(int), typeof(bool)])!.Invoke([port, false]);
            server.previous = SetInstance.Invoke(null, [server.client]);
            Assert.True(await server.client.Connect());
            server.stream = (await server.listener.AcceptTcpClientAsync()).GetStream();

            Task<INDITelescope> create = Task.Run(() =>
                new INDITelescope(new INDIDeviceInfo { Id = Name, Name = Name, Interface = DeviceInterface.TELESCOPE_INTERFACE }));
            await server.ReadUntil($"device=\"{Name}\"");
            await server.Send(string.Concat(
                Vector("def", "CONNECTION", PropertyState.Ok, "CONNECT", "DISCONNECT", "CONNECT"),
                Vector("def", "TELESCOPE_MOTION_WE", PropertyState.Idle, "MOTION_WEST", "MOTION_EAST", null),
                Vector("def", "TELESCOPE_MOTION_NS", PropertyState.Idle, "MOTION_NORTH", "MOTION_SOUTH", null)));
            server.telescope = await create.WaitAsync(Timeout);
            await server.Until(() => server.telescope.GetSwitchProperty("TELESCOPE_MOTION_NS") != null);
            server.received = "";
            return server;
        }

        private static string Vector(string kind, string name, PropertyState state, string first, string second, string? on)
        {
            string element = kind == "def" ? "defSwitch" : "oneSwitch";
            string Switch(string s) => $"<{element} name=\"{s}\">{(s == on ? "On" : "Off")}</{element}>";
            string rule = kind == "def" ? " perm=\"rw\" rule=\"AtMostOne\"" : "";
            return $"<{kind}SwitchVector device=\"{Name}\" name=\"{name}\" state=\"{state}\"{rule} timeout=\"60\">{Switch(first)}{Switch(second)}</{kind}SwitchVector>\n";
        }

        public async Task Report(string name, PropertyState state, string first, string second, string? on)
        {
            await Send(Vector("set", name, state, first, second, on));
            await Until(() => telescope.GetSwitchProperty(name).State == state);
        }

        private async Task Send(string xml) => await stream.WriteAsync(Encoding.UTF8.GetBytes(xml));

        private async Task Until(Func<bool> condition)
        {
            for (int i = 0; i < 1000 && !condition(); i++) await Task.Delay(10);
            Assert.True(condition());
        }

        private async Task ReadUntil(string text)
        {
            var buffer = new byte[4096];
            using var timeout = new CancellationTokenSource(Timeout);
            while (!received.Contains(text)) received += Encoding.UTF8.GetString(buffer, 0, await stream.ReadAsync(buffer, timeout.Token));
        }

        public async Task<string> NextCommand()
        {
            const string end = "</newSwitchVector>";
            await ReadUntil(end);
            int length = received.IndexOf(end) + end.Length;
            string command = received[..length];
            received = received[length..];
            return command;
        }

        /// <summary>A question of the client proves that nothing was sent before it.</summary>
        public async Task AssertNoCommand()
        {
            client.GetProperties(Name, "MARKER");
            await ReadUntil("MARKER");
            Assert.DoesNotContain("newSwitchVector", received);
        }

        public void Dispose()
        {
            client.Dispose();
            // Never null: PINS would then start the indiserver of the machine
            SetInstance.Invoke(null, [previous ?? client]);
            stream.Dispose();
            listener.Stop();
        }
    }
}
