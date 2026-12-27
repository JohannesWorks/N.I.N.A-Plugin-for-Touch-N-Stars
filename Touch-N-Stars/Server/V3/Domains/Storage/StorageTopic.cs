using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>A USB drive in the topic <c>storage</c>.</summary>
internal sealed record DriveInfoV3(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("state")] string State)
{
    public const string Preparing = "preparing";
    public const string Ready = "ready";
    public const string ReadOnly = "readOnly";
    public const string Unreadable = "unreadable";
    public const string Ejected = "ejected";

    [JsonPropertyName("path")] public string Path { get; init; }
    [JsonPropertyName("freeBytes")] public long? FreeBytes { get; init; }
    [JsonPropertyName("totalBytes")] public long? TotalBytes { get; init; }
}

internal sealed record StorageTopic([property: JsonPropertyName("drives")] IReadOnlyList<DriveInfoV3> Drives);

/// <summary>
/// Follows the USB drives: gives each an id when it is plugged in, mounts it if nobody else does, and remembers what was
/// ejected, so that it is not mounted again while it is still plugged in.
/// </summary>
/// <param name="imageFolder">Of the active profile. The drive it is on is not offered: nobody copies images onto themselves, or ejects them.</param>
internal sealed class StorageSource(
    IUsbDrives drives, Func<string> imageFolder, LiveState state, Action<string> logWarning, TimeProvider time = null) : ITopicSource
{
    private const string Topic = "storage";
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    /// <summary>The desktop of a Raspberry Pi needs up to 4 s.</summary>
    public static readonly TimeSpan MountsAfter = TimeSpan.FromSeconds(6);

    private sealed class Known(string id, long since)
    {
        public string Id { get; } = id;
        public long Since { get; } = since;
        public UsbDrive Drive;
        public bool MountTried;
        public bool MountFailed;
        public bool Ejected;
    }

    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<string, Known> known = new();
    private PollingSource source;
    private StorageTopic last;
    private long lastRead;
    private int lastNumber;

    public void Start() => (source = new PollingSource(Topic, () => Task.FromResult<object>(ReadNowAndThen()), state, logWarning, this.time)).Start();

    public void Dispose() => source?.Dispose();

    private StorageTopic ReadNowAndThen()
    {
        lock (gate)
        {
            if (last != null && time.GetElapsedTime(lastRead) < Interval) return last;
        }
        return Read();
    }

    private StorageTopic Read()
    {
        IReadOnlyList<UsbDrive> found = drives.Read();
        lock (gate)
        {
            foreach (string gone in known.Keys.Except(found.Select(drive => drive.Key)).ToArray()) known.Remove(gone);
            foreach (UsbDrive drive in found)
            {
                // Windows gives the next stick the same letter
                if (!known.TryGetValue(drive.Key, out Known entry) || (drive.Path != null && entry.Drive.Path != null && entry.Drive.Volume != drive.Volume))
                {
                    known[drive.Key] = entry = new Known($"{state.Session}-{++lastNumber}", time.GetTimestamp());
                }
                entry.Drive = drive;
                if (drive.Path != null)
                {
                    // Somebody has mounted it again, or for us
                    entry.Ejected = entry.MountFailed = false;
                }
                else if (!entry.Ejected && !entry.MountTried && time.GetElapsedTime(entry.Since) >= MountsAfter)
                {
                    entry.MountTried = true;
                    _ = MountAsync(entry, drive);
                }
            }
            lastRead = time.GetTimestamp();
            return last = new StorageTopic(known.Values.Where(entry => !HoldsImages(entry.Drive)).Select(ToTopic).ToArray());
        }
    }

    private async Task MountAsync(Known entry, UsbDrive drive)
    {
        try
        {
            await Task.Run(() => drives.MountAsync(drive)).ConfigureAwait(false);
            Read();
        }
        catch (Exception ex)
        {
            logWarning($"v3: the USB drive '{drive.Name}' could not be mounted: {ex.Message}");
            lock (gate) entry.MountFailed = true;
        }
    }

    private bool HoldsImages(UsbDrive drive)
    {
        if (drive.Path == null || imageFolder() is not { Length: > 0 } folder) return false;
        return CopyPlan.IsWithin(folder, drive.Path);
    }

    private static DriveInfoV3 ToTopic(Known entry)
    {
        UsbDrive drive = entry.Drive;
        if (drive.Path == null)
        {
            return new DriveInfoV3(entry.Id, drive.Name,
                entry.Ejected ? DriveInfoV3.Ejected : entry.MountFailed ? DriveInfoV3.Unreadable : DriveInfoV3.Preparing);
        }
        return new DriveInfoV3(entry.Id, drive.Name, drive.CanWrite ? DriveInfoV3.Ready : DriveInfoV3.ReadOnly)
        {
            Path = drive.Path,
            FreeBytes = drive.FreeBytes,
            TotalBytes = drive.TotalBytes
        };
    }

    /// <summary>As it is at this moment, null if it is not plugged in.</summary>
    public (DriveInfoV3 Info, UsbDrive Drive)? Find(string id)
    {
        Read();
        lock (gate)
        {
            Known entry = known.Values.FirstOrDefault(entry => entry.Id == id);
            return entry == null || HoldsImages(entry.Drive) ? null : (ToTopic(entry), entry.Drive);
        }
    }

    public void MarkEjected(string id)
    {
        lock (gate)
        {
            if (known.Values.FirstOrDefault(entry => entry.Id == id) is { } entry) entry.Ejected = true;
        }
        Read();
    }
}
