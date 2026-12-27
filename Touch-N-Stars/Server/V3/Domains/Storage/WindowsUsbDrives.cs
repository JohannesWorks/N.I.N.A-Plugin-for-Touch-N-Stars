using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace TouchNStars.Server.V3.Domains;

/// <summary>Windows mounts a drive by itself. USB sticks count as removable, USB disks as fixed ones, so those are asked for their bus.</summary>
internal sealed class WindowsUsbDrives : IUsbDrives
{
    private const uint GenericReadWrite = 0xC0000000;
    private const uint ShareReadWrite = 3;
    private const uint OpenExisting = 3;
    private const uint QueryProperty = 0x002D1400;
    private const uint LockVolume = 0x00090018;
    private const uint DismountVolume = 0x00090020;
    private const uint MediaRemoval = 0x002D4804;
    private const uint EjectMedia = 0x002D4808;
    private const int BusTypeOffset = 28;
    private const int BusTypeUsb = 7;

    public IReadOnlyList<UsbDrive> Read()
    {
        string system = Path.GetPathRoot(Environment.SystemDirectory);
        var drives = new List<UsbDrive>();
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            // Asking a network drive for anything else can take long
            if (drive.DriveType is not (DriveType.Removable or DriveType.Fixed) || drive.Name.Equals(system, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                // An SD card in a built-in reader is as good as a stick
                if ((drive.DriveType == DriveType.Fixed && !IsUsb(drive.Name)) || !drive.IsReady) continue;
                string letter = drive.Name.TrimEnd('\\');
                string name = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? letter : $"{drive.VolumeLabel} ({letter})";
                drives.Add(new UsbDrive(drive.Name, name, drive.RootDirectory.FullName, drive.DriveFormat)
                {
                    Volume = $"{drive.VolumeLabel}/{drive.TotalSize}",
                    CanWrite = !IsReadOnly(drive.Name),
                    FreeBytes = drive.AvailableFreeSpace,
                    TotalBytes = drive.TotalSize
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Being pulled out just now
            }
        }
        return drives;
    }

    public Task MountAsync(UsbDrive drive) => throw new NotSupportedException("Windows mounts drives by itself");

    /// <summary>Windows writes to removable drives at once unless the user has changed that.</summary>
    public void Flush(UsbDrive drive)
    {
    }

    public async Task EjectAsync(UsbDrive drive, CancellationToken token)
    {
        using SafeFileHandle volume = CreateFile(Device(drive.Key), GenericReadWrite, ShareReadWrite, 0, OpenExisting, 0, 0);
        if (volume.IsInvalid)
        {
            const int accessDenied = 5;
            var error = new Win32Exception();
            // Only an administrator may do it with a USB disk
            throw error.NativeErrorCode == accessDenied ? new DriveNotEjectableException(error.Message) : error;
        }
        FlushFileBuffers(volume);
        for (int attempt = 0; !Control(volume, LockVolume); attempt++)
        {
            if (attempt == 10) throw new DriveInUseException($"The drive cannot be locked: {new Win32Exception().Message}");
            await Task.Delay(500, token);
        }
        if (!Control(volume, DismountVolume)) throw new Win32Exception();
        DeviceIoControl(volume, MediaRemoval, [0], 1, null, 0, out _, 0);
        // A USB disk is no removable medium; Windows can only take the whole device away
        if (!Control(volume, EjectMedia)) throw new DriveNotEjectableException($"Windows cannot eject this drive: {new Win32Exception().Message}");
    }

    private static string Device(string root) => @"\\.\" + root.TrimEnd('\\');

    private static bool IsUsb(string root)
    {
        // Without access rights, which is enough to ask and needs no administrator
        using SafeFileHandle volume = CreateFile(Device(root), 0, ShareReadWrite, 0, OpenExisting, 0, 0);
        // STORAGE_PROPERTY_QUERY for the STORAGE_DEVICE_DESCRIPTOR
        var descriptor = new byte[1024];
        return !volume.IsInvalid && DeviceIoControl(volume, QueryProperty, new byte[12], 12, descriptor, descriptor.Length, out int length, 0)
            && length >= BusTypeOffset + sizeof(int) && BitConverter.ToInt32(descriptor, BusTypeOffset) == BusTypeUsb;
    }

    private static bool IsReadOnly(string root)
    {
        const uint readOnlyVolume = 0x00080000;
        return GetVolumeInformation(root, null, 0, 0, 0, out uint flags, null, 0) && (flags & readOnlyVolume) != 0;
    }

    private static bool Control(SafeFileHandle volume, uint code) => DeviceIoControl(volume, code, null, 0, null, 0, out _, 0);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushFileBuffers(SafeFileHandle file);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(string root, char[] name, int nameSize, nint serial, nint maximumComponent, out uint flags, char[] fileSystem, int fileSystemSize);
}
