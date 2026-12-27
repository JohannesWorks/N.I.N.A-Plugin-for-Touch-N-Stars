using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TouchNStars.Server.V3.Domains;

/// <summary>A partition of a USB drive as the system has it at this moment.</summary>
/// <param name="Key">The same for as long as it is plugged in.</param>
/// <param name="Path">Where its files are, null while it is not mounted.</param>
/// <param name="FileSystem">In the words of the system, null if it does not know it.</param>
internal sealed record UsbDrive(string Key, string Name, string Path, string FileSystem)
{
    public bool CanWrite { get; init; }
    public long FreeBytes { get; init; }
    public long TotalBytes { get; init; }

    /// <summary>What is on it, to find out that another one has taken its place.</summary>
    public string Volume { get; init; }

    /// <summary>FAT32 cannot hold a file of 4 GB.</summary>
    public long LargestFile => FileSystem?.ToLowerInvariant() is "vfat" or "msdos" or "fat32" or "fat" ? uint.MaxValue : long.MaxValue;
}

/// <summary>The drive could not be ejected because a program still uses it.</summary>
internal sealed class DriveInUseException(string message) : Exception(message);

/// <summary>This computer cannot eject the drive, whoever uses it.</summary>
internal sealed class DriveNotEjectableException(string message) : Exception(message);

/// <summary>The USB drives of this computer. Every method may block.</summary>
internal interface IUsbDrives
{
    /// <summary>Without those the system runs from.</summary>
    IReadOnlyList<UsbDrive> Read();

    /// <summary>Mounts one that nobody else has mounted. Throws if that does not work.</summary>
    Task MountAsync(UsbDrive drive);

    /// <summary>Writes what is outstanding, without unmounting. Throws if that did not work.</summary>
    void Flush(UsbDrive drive);

    /// <summary>Writes what is outstanding and unmounts. Throws <see cref="DriveInUseException"/> if it is in use, <see cref="DriveNotEjectableException"/> if it never works.</summary>
    Task EjectAsync(UsbDrive drive, CancellationToken token);
}

internal static class UsbDrives
{
    public static IUsbDrives OfThisComputer() => OperatingSystem.IsWindows() ? new WindowsUsbDrives() : new LinuxUsbDrives();
}
