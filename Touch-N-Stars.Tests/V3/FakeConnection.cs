using System.Reflection;
using System.Windows.Input;
using NINA.Core.Enum;
using NINA.Equipment.Equipment;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.ViewModel;

namespace TouchNStars.Tests.V3;

/// <summary>A driver, with a few of the settings only some have.</summary>
internal class FakeDriver(string id) : IDevice
{
    public string Id { get; } = id;
    public string Name => $"{Id} name";
    public string DisplayName => $"{Id} display name";
    public string Category => "Tests";
    public bool HasSetupDialog => true;
    public bool Connected => true;
    public string Description => "";
    public string DriverInfo => "";
    public string DriverVersion => "";
    public IList<string> SupportedActions => [];

#pragma warning disable CS0067
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
#pragma warning restore CS0067
    public Task<bool> Connect(CancellationToken token) => throw new InvalidOperationException("NINA connects, not the plugin");
    public void Disconnect() => throw new InvalidOperationException("NINA disconnects, not the plugin");
    public void SetupDialog() => throw new InvalidOperationException("must not be called");
    public string Action(string actionName, string actionParameters) => "";
    public string SendCommandString(string command, bool raw = true) => "";
    public bool SendCommandBool(string command, bool raw = true) => false;
    public void SendCommandBlind(string command, bool raw = true)
    {
    }
}

/// <summary>A button of NINA's user interface.</summary>
internal sealed class FakeCommand : ICommand
{
    public List<object?> Presses { get; } = new();
    public Action<object?> WhenPressed { get; set; } = _ => { };

#pragma warning disable CS0067
    public event EventHandler? CanExecuteChanged;
#pragma warning restore CS0067
    public bool IsRunning { get; set; }
    public bool CanExecute(object? parameter) => !IsRunning;

    public void Execute(object? parameter)
    {
        lock (Presses) Presses.Add(parameter);
        WhenPressed(parameter);
    }
}

/// <summary>
/// The view model behind a mediator with what the plugin uses of it, and the mediator's connecting. The names are checked
/// against those of NINA in <see cref="NinaViewModelTests"/>.
/// </summary>
internal sealed class FakeConnection
{
    private readonly IFakeDevice device;

    public FakeConnection(IFakeDevice device)
    {
        this.device = device;
        Connecting = () => Task.FromResult(true);
        DeviceChooserVM = InterfaceFake.Create<IDeviceChooserVM>((method, args) =>
        {
            switch (method.Name)
            {
                case "get_Devices": return Listed;
                case "get_SelectedDevice": return Selected;
                case "set_SelectedDevice": Selected = (IDevice)args![0]!; return null;
                default: return null;
            }
        });
    }

    public IDeviceChooserVM DeviceChooserVM { get; }
    public FakeCommand CancelConnectCommand { get; } = new();
    public FakeCommand HaltCommand { get; } = new();
    public FakeCommand HaltFocuserCommand { get; } = new();
    public FakeCommand FindHomeCommand { get; } = new();
    public FakeCommand ParkCommand { get; } = new();
    public FakeCommand ClearGraphCommand { get; } = new();
    public GuideStepsHistory GuideStepsHistory { get; } = new(100, GuiderScaleEnum.ARCSECONDS, 4);

    // Of the camera
    public FakeCommand CancelCoolCamCommand { get; } = new();
    public bool TempChangeRunning { get; set; }
    public double CoolingDuration { get; set; } = 10;
    public double WarmingDuration { get; set; } = -1;
    public ICamera? Cam { get; set; }

    public List<IDevice> Listed { get; } = [new FakeDriver("No_Device"), new FakeDriver("Simulator"), new FakeDriver("Other")];
    public IDevice? Selected { get; set; }

    /// <summary>What NINA answers; a device is connected after a yes.</summary>
    public Func<Task<bool>> Connecting { get; set; }
    public Func<Task> Disconnecting { get; set; } = () => Task.CompletedTask;
    public Func<Task> Scanning { get; set; } = () => Task.CompletedTask;
    public int Connects;
    public int Disconnects;
    public int Rescans;

    /// <summary>Null if it is about something else.</summary>
    public object? Answer(MethodInfo method)
    {
        switch (method.Name)
        {
            case "Connect":
                Interlocked.Increment(ref Connects);
                return Connect();
            case "Disconnect":
                Interlocked.Increment(ref Disconnects);
                return Disconnect();
            case "Rescan":
                Interlocked.Increment(ref Rescans);
                return Rescan();
            default: return null;
        }
    }

    private async Task<bool> Connect()
    {
        bool connected = await Connecting();
        if (connected) device.Use(true);
        return connected;
    }

    private async Task Disconnect()
    {
        await Disconnecting();
        device.Use(false);
    }

    private async Task<IList<string>> Rescan()
    {
        await Scanning();
        return [];
    }
}
