using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// Read from /sys, /proc and the database of udev, so that asking every two seconds starts no process.
///
/// A desktop mounts a stick by itself. NINA on a Raspberry Pi is a service without a session, which udisks does not allow
/// to mount anything; there it goes through sudo, which needs no password on a Raspberry Pi.
/// </summary>
/// <param name="root">Only for tests: the folder that stands for "/".</param>
internal sealed partial class LinuxUsbDrives(string root = "/") : IUsbDrives
{
    private const string OwnMounts = "/media/touch-n-stars";
    private const int WriteAccess = 2;
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Unmounting writes everything that is outstanding, which takes a slow stick minutes.</summary>
    private static readonly TimeSpan UnmountTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Where a drive a user plugs in is mounted. A drive with a mount anywhere else belongs to the system.</summary>
    private static readonly string[] UserMounts = ["/media/", "/run/media/", "/mnt/"];

    private int cleaning;

    private sealed record Mount(string Device, string Path, bool ReadOnly, string FileSystem);

    public IReadOnlyList<UsbDrive> Read()
    {
        string blocks = Path.Combine(root, "sys/class/block");
        if (!Directory.Exists(blocks)) return [];
        Mount[] mounted = ReadMounts().ToArray();
        CleanUp(mounted.Where(IsLeftOver).ToArray());
        var usb = new List<(string Name, string Folder)>();
        foreach (string link in Directory.GetFileSystemEntries(blocks))
        {
            string target = LinkedFrom(link);
            // .../usb1/1-1/1-1:1.0/host0/target0:0:0/0:0:0:0/block/sda/sda1
            if (target != null && UsbDevice().IsMatch(target)) usb.Add((Path.GetFileName(link), target));
        }
        if (usb.Count == 0) return [];

        ILookup<string, Mount> mounts = mounted.Where(mount => !IsLeftOver(mount)).ToLookup(mount => mount.Device);
        var drives = new List<UsbDrive>();
        foreach (var disk in usb.GroupBy(device => DiskFolder(device.Folder)))
        {
            var parts = disk.Select(device => (device.Name, device.Folder, Device: Text(device.Folder, "dev"))).Where(part => part.Device != null).ToArray();
            if (parts.Any(part => mounts[part.Device].Any(mount => !UserMounts.Any(mount.Path.StartsWith)))) continue;
            bool isPartitioned = parts.Any(part => IsPartition(part.Folder));
            foreach (var part in parts)
            {
                if (isPartitioned != IsPartition(part.Folder)) continue;
                // A card reader without a card
                if (!long.TryParse(Text(part.Folder, "size"), out long sectors) || sectors == 0) continue;
                if (ReadDrive(part.Name, part.Device, sectors * 512, mounts[part.Device].LastOrDefault(), Text(part.Folder, "diskseq") ?? Text(disk.Key, "diskseq")) is { } drive) drives.Add(drive);
            }
        }
        return drives.OrderBy(drive => drive.Key, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Of a drive that was pulled out without being ejected. udisks removes such mounts of its own; ours stay, and the next
    /// drive gets the same device. So the number of the disk, which is never used again, is part of the folder.
    /// </summary>
    private bool IsLeftOver(Mount mount)
    {
        if (!mount.Path.StartsWith(OwnMounts + "/")) return false;
        string device = LinkedFrom(Path.Combine(root, "sys/dev/block", mount.Device));
        return device == null || !mount.Path.EndsWith($"-{Text(DiskFolder(device), "diskseq")}");
    }

    private void CleanUp(Mount[] leftOver)
    {
        if (leftOver.Length == 0 || Interlocked.Exchange(ref cleaning, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (Mount mount in leftOver)
                {
                    // Lazy: a program may still have a file open there
                    await RunAsAdministratorAsync("umount", ["-l", mount.Path], ProcessTimeout);
                    await RunAsAdministratorAsync("rmdir", [mount.Path], ProcessTimeout);
                }
            }
            finally
            {
                Interlocked.Exchange(ref cleaning, 0);
            }
        });
    }

    /// <returns>Null for a partition that is not for files of users.</returns>
    private UsbDrive ReadDrive(string name, string device, long size, Mount mount, string sequence)
    {
        Dictionary<string, string> known = ReadUdev(device);
        const string efiSystem = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b";
        if (mount == null && (known.GetValueOrDefault("ID_PART_ENTRY_TYPE") == efiSystem || known.GetValueOrDefault("ID_FS_TYPE") == "swap")) return null;

        string label = Unescape(known.GetValueOrDefault("ID_FS_LABEL_ENC"));
        if (string.IsNullOrWhiteSpace(label)) label = $"USB {Math.Max(1, Math.Round(size / 1e9)):0} GB";
        // The number of the disk is new with every plugging in; the kernel has it since 5.15
        string key = $"{name}/{sequence}";
        string volume = known.GetValueOrDefault("ID_FS_UUID");
        if (mount == null) return new UsbDrive(key, label, null, known.GetValueOrDefault("ID_FS_TYPE")) { Volume = volume };

        var drive = new UsbDrive(key, label, mount.Path, mount.FileSystem) { Volume = volume, CanWrite = !mount.ReadOnly && MayWrite(mount.Path) };
        try
        {
            var space = new DriveInfo(mount.Path);
            return drive with { FreeBytes = space.AvailableFreeSpace, TotalBytes = space.TotalSize };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Being pulled out just now
            return drive with { CanWrite = false };
        }
    }

    private static bool IsPartition(string folder) => File.Exists(Path.Combine(folder, "partition"));

    private static string DiskFolder(string folder) => IsPartition(folder) ? Path.GetDirectoryName(folder) : folder;

    /// <returns>Null if it is gone.</returns>
    private static string LinkedFrom(string link)
    {
        try
        {
            return new DirectoryInfo(link).ResolveLinkTarget(returnFinalTarget: true) is { Exists: true } target ? target.FullName : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Text(string folder, string file)
    {
        try
        {
            return File.ReadAllText(Path.Combine(folder, file)).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>What udev has found out: E:ID_FS_LABEL_ENC=My\x20Stick. Empty in a container.</summary>
    private Dictionary<string, string> ReadUdev(string device)
    {
        var values = new Dictionary<string, string>();
        foreach (string line in (Text(Path.Combine(root, "run/udev/data"), $"b{device}") ?? "").Split('\n'))
        {
            int end = line.IndexOf('=');
            if (line.StartsWith("E:") && end > 0) values[line[2..end]] = line[(end + 1)..];
        }
        return values;
    }

    /// <summary>"249 26 8:1 / /media/pi/My\040Stick rw,nosuid shared:199 - vfat /dev/sda1 rw,uid=1000"</summary>
    private IEnumerable<Mount> ReadMounts()
    {
        foreach (string line in (Text(Path.Combine(root, "proc/self"), "mountinfo") ?? "").Split('\n'))
        {
            string[] sides = line.Split(" - ", 2);
            string[] ours = sides[0].Split(' ');
            if (sides.Length < 2 || ours.Length < 6) continue;
            string[] theirs = sides[1].Split(' ');
            bool readOnly = IsReadOnly(ours[5]) || (theirs.Length > 2 && IsReadOnly(theirs[2]));
            string device = ours[2];
            // ntfs-3g and others in user space have a number of their own, and so has btrfs
            if (theirs.Length > 1 && theirs[1].StartsWith("/dev/") && Text(Path.Combine(root, "sys/class/block", Path.GetFileName(theirs[1])), "dev") is { } real) device = real;
            yield return new Mount(device, UnescapeOctal(ours[4]), readOnly, theirs[0]);
        }

        static bool IsReadOnly(string options) => options.Split(',').Contains("ro");
    }

    private static string UnescapeOctal(string text) =>
        Octal().Replace(text, match => ((char)Convert.ToInt32(match.Groups[1].Value, 8)).ToString());

    /// <summary>udev escapes byte by byte, so one letter can be several.</summary>
    private static string Unescape(string text)
    {
        if (text == null) return null;
        var bytes = new List<byte>();
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 3 < text.Length && text[i + 1] == 'x'
                && byte.TryParse(text.AsSpan(i + 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte value))
            {
                bytes.Add(value);
                i += 3;
            }
            else
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(text, i, 1));
            }
        }
        return Encoding.UTF8.GetString(bytes.ToArray()).Trim();
    }

    private static bool MayWrite(string path) => access(path, WriteAccess) == 0;

    [DllImport("libc", SetLastError = true)]
    private static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int syncfs(int file);

    [DllImport("libc")]
    private static extern int close(int file);

    [DllImport("libc")]
    private static extern uint getegid();

    public async Task MountAsync(UsbDrive drive)
    {
        string device = DeviceOf(drive);
        // Works with a session of a desktop, and where the administrator has allowed it
        if (await RunAsync("udisksctl", ["mount", "--no-user-interaction", "-b", device], ProcessTimeout) == null) return;

        string path = $"{OwnMounts}/{Regex.Replace(drive.Name, @"[^\w\-. ]", "_").Trim('.', ' ')}-{drive.Key.Replace('/', '-')}";
        if (await RunAsAdministratorAsync("mkdir", ["-p", path], ProcessTimeout) is { } noFolder) throw new IOException(noFolder);
        // These have no owners; without it everything would belong to the administrator
        string owner = drive.FileSystem is "vfat" or "exfat" or "ntfs" or "ntfs3" or "msdos" ? $",uid={geteuid()},gid={getegid()}" : "";
        if (await RunAsAdministratorAsync("mount", ["-o", $"nosuid,nodev,noexec{owner}", device, path], ProcessTimeout) is not { } error) return;
        await RunAsAdministratorAsync("rmdir", [path], ProcessTimeout);
        throw new IOException(error);
    }

    public void Flush(UsbDrive drive) => FlushFileSystem(drive.Path);

    /// <summary>Writes everything that is outstanding on the drive this folder is on, also the names of the files. Throws if that did not work.</summary>
    public static void FlushFileSystem(string path)
    {
        int folder = open(path, 0);
        int error = folder < 0 || syncfs(folder) != 0 ? Marshal.GetLastPInvokeError() : 0;
        if (folder >= 0) _ = close(folder);
        if (error != 0) throw new IOException($"The drive could not be written to: {Marshal.GetPInvokeErrorMessage(error)}", error);
    }

    public async Task EjectAsync(UsbDrive drive, CancellationToken token)
    {
        string device = DeviceOf(drive);
        string error = null;
        // The file manager, or whoever looks at the free space, may hold it for a moment
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(1), token);
            bool isOurs = drive.Path.StartsWith(OwnMounts + "/");
            error = isOurs ? null : await RunAsync("udisksctl", ["unmount", "--no-user-interaction", "-b", device], UnmountTimeout);
            if (isOurs || error != null) error = await RunAsAdministratorAsync("umount", [drive.Path], UnmountTimeout);
            if (!ReadMounts().Any(mount => mount.Path == drive.Path))
            {
                if (isOurs) await RunAsAdministratorAsync("rmdir", [drive.Path], ProcessTimeout);
                return;
            }
        }
        throw new DriveInUseException(error ?? "The drive is still mounted");
    }

    private static string DeviceOf(UsbDrive drive) => "/dev/" + drive.Key[..drive.Key.IndexOf('/')];

    private static Task<string> RunAsAdministratorAsync(string program, string[] arguments, TimeSpan timeout) =>
        geteuid() == 0 ? RunAsync(program, arguments, timeout) : RunAsync("sudo", ["-n", program, .. arguments], timeout);

    /// <returns>Null if it worked, otherwise what the program said.</returns>
    private static async Task<string> RunAsync(string program, string[] arguments, TimeSpan timeout)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(program, arguments) { RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true }
        };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return $"{program}: {ex.Message}";
        }
        process.StandardInput.Close();
        using var tooLong = new CancellationTokenSource(timeout);
        try
        {
            Task<string> errors = process.StandardError.ReadToEndAsync(tooLong.Token);
            await process.StandardOutput.ReadToEndAsync(tooLong.Token);
            string said = (await errors).Trim();
            await process.WaitForExitAsync(tooLong.Token);
            return process.ExitCode == 0 ? null : $"{program}: {(said == "" ? $"exit code {process.ExitCode}" : said)}";
        }
        catch (OperationCanceledException)
        {
            return $"{program}: no answer after {timeout.TotalSeconds} s";
        }
    }

    [GeneratedRegex(@"/usb\d+/")]
    private static partial Regex UsbDevice();

    [GeneratedRegex(@"\\([0-7]{3})")]
    private static partial Regex Octal();
}
