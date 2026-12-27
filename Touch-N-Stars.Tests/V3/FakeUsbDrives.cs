using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Tests.V3;

/// <summary>USB drives that are folders of the test.</summary>
internal sealed class FakeUsbDrives : IUsbDrives
{
    private readonly object gate = new();
    private List<UsbDrive> drives = new();

    public Exception? MountFails { get; set; }
    public Exception? EjectFails { get; set; }
    public Exception? FlushFails { get; set; }
    public int Mounted { get; private set; }
    public int Flushed { get; private set; }

    /// <summary>Called when the drives are read, for something that happens during a copy.</summary>
    public Action WhenRead { get; set; } = () => { };

    public void Plug(params UsbDrive[] plugged)
    {
        lock (gate) drives = [.. plugged];
    }

    public IReadOnlyList<UsbDrive> Read()
    {
        WhenRead();
        lock (gate) return drives.ToArray();
    }

    public Task MountAsync(UsbDrive drive)
    {
        Mounted++;
        return MountFails != null ? Task.FromException(MountFails) : Task.CompletedTask;
    }

    public void Flush(UsbDrive drive)
    {
        Flushed++;
        if (FlushFails != null) throw FlushFails;
    }

    public Task EjectAsync(UsbDrive drive, CancellationToken token)
    {
        if (EjectFails != null) return Task.FromException(EjectFails);
        lock (gate) drives = drives.Select(other => other.Key == drive.Key ? other with { Path = null } : other).ToList();
        return Task.CompletedTask;
    }
}
