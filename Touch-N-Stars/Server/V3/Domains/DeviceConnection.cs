using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using NINA.Equipment.Equipment;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Interfaces.ViewModel;
using TouchNStars.Server.V3.Platform;

namespace TouchNStars.Server.V3.Domains;

/// <summary>A device NINA can be connected to. The names are those of the ninaAPI, whose list has more fields.</summary>
internal sealed record DeviceEntry(string Id, string Name, string DisplayName, string Category, bool HasSetupDialog, string DriverInfo);

internal sealed record DeviceList([property: JsonPropertyName("devices")] IReadOnlyList<DeviceEntry> Devices);

/// <summary>Choosing, connecting and disconnecting one kind of device in NINA.</summary>
internal interface IDeviceConnection
{
    bool IsConnected { get; }

    /// <summary>What NINA found with its last search; does not ask any driver.</summary>
    IReadOnlyList<DeviceEntry> Devices { get; }

    /// <summary>The device NINA connects to next, null if there is none.</summary>
    string SelectedId { get; }

    /// <summary>False if the device is not in the list.</summary>
    bool Select(string id);

    /// <summary>False if it did not work; NINA only logs why.</summary>
    Task<bool> ConnectAsync();

    /// <summary>Without effect unless NINA is waiting for the driver at this moment.</summary>
    void CancelConnect();

    Task DisconnectAsync();
    Task RescanAsync();

    /// <summary>The files whose messages in NINA's log are about this device.</summary>
    IReadOnlyCollection<string> LogFiles { get; }
}

internal sealed class DeviceConnection<THandler, TConsumer, TInfo>(IDeviceMediator<THandler, TConsumer, TInfo> mediator) : IDeviceConnection
    where THandler : IDeviceVM<TInfo>
    where TConsumer : IDeviceConsumer<TInfo>
    where TInfo : DeviceInfo
{
    private IDeviceChooserVM Chooser => NinaViewModel.Property<IDeviceChooserVM>(mediator, "DeviceChooserVM");

    private IEnumerable<IDevice> Usable => Chooser.Devices.ToArray().Where(device => device != null && V3Platform.CanUse(device));

    public bool IsConnected => mediator.GetInfo()?.Connected == true;

    public IReadOnlyList<DeviceEntry> Devices => Usable
        .Select(device => new DeviceEntry(device.Id, device.Name, device.DisplayName, device.Category, device.HasSetupDialog, device.DriverInfo ?? "")).ToArray();

    public string SelectedId => Chooser.SelectedDevice?.Id;

    public bool Select(string id)
    {
        IDevice device = Usable.FirstOrDefault(device => device.Id == id);
        if (device == null) return false;
        Chooser.SelectedDevice = device;
        return true;
    }

    public Task<bool> ConnectAsync() => mediator.Connect();

    public void CancelConnect() => NinaViewModel.Execute(mediator, "CancelConnectCommand");

    public Task DisconnectAsync() => mediator.Disconnect();

    public Task RescanAsync() => mediator.Rescan();

    public IReadOnlyCollection<string> LogFiles
    {
        get
        {
            // The guide camera of PINS is a camera, and its base class does the logging
            var files = new List<string>();
            for (Type type = NinaViewModel.Of(mediator).GetType(); type != null && type != typeof(object); type = type.BaseType)
            {
                files.Add(type.Name + ".cs");
            }
            return files;
        }
    }
}
