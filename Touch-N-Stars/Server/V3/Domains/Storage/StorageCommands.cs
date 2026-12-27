using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

internal sealed record PendingCopy(
    [property: JsonPropertyName("files")] int Files,
    [property: JsonPropertyName("bytes")] long Bytes,
    [property: JsonPropertyName("present")] int Present,
    [property: JsonPropertyName("tooLarge")] int TooLarge,
    [property: JsonPropertyName("fits")] bool Fits)
{
    [JsonPropertyName("fittingFiles")] public int? FittingFiles { get; init; }
    [JsonPropertyName("fittingBytes")] public long? FittingBytes { get; init; }
}

internal sealed record CopyResult(
    [property: JsonPropertyName("drive")] string Drive,
    [property: JsonPropertyName("files")] int Files,
    [property: JsonPropertyName("bytes")] long Bytes,
    [property: JsonPropertyName("present")] int Present,
    [property: JsonPropertyName("tooLarge")] int TooLarge,
    [property: JsonPropertyName("noRoom")] int NoRoom,
    [property: JsonPropertyName("failed")] int Failed,
    [property: JsonPropertyName("ejected")] bool Ejected);

/// <summary>Copies images to a USB drive and ejects it.</summary>
/// <param name="imageFolder">Of the active profile.</param>
/// <param name="isRigBusy">Copies slowly meanwhile.</param>
internal sealed class StorageCommands(
    IUsbDrives drives, StorageSource source, Func<string> imageFolder, Func<bool> isRigBusy, Jobs jobs, Action<string> logWarning)
{
    private static readonly string[] AllDrives = ["storage"];

    /// <summary>One disk full of images at the speed of a slow stick</summary>
    private static readonly TimeSpan CopyTimeout = TimeSpan.FromDays(3);

    /// <summary>A slow stick answers only once it has written what it was given.</summary>
    private static readonly TimeSpan CancelGrace = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim oneReader = new(1, 1);

    public async Task<CommandResult> PendingAsync(string id, CancellationToken token)
    {
        await oneReader.WaitAsync(token);
        try
        {
            if (Refuse(id, null, out UsbDrive drive) is { } refusal) return refusal;
            CopyPlan plan = await Task.Run(() => CopyPlan.Create(imageFolder(), null, drive, DateTime.UtcNow, token), token);
            var pending = new PendingCopy(plan.Files.Count, plan.Bytes, plan.Present, plan.TooLarge, plan.Room <= drive.FreeBytes);
            if (pending.Fits) return new CommandResult(200, pending);
            List<PlannedFile> fitting = plan.NewestWithin(drive.FreeBytes);
            return new CommandResult(200, pending with { FittingFiles = fitting.Count, FittingBytes = fitting.Sum(file => file.Size) });
        }
        catch (IOException) when (source.Find(id) == null)
        {
            return NotFound();
        }
        finally
        {
            oneReader.Release();
        }
    }

    /// <param name="fill">If not everything fits, the newest files there is room for instead of none.</param>
    public CommandResult Copy(string id, IReadOnlyList<string> paths, bool fill, bool eject) => jobs.Start(
        new JobPlan("storage.copy", AllDrives, context => CopyAsync(id, paths, fill, eject, context)) { Timeout = CopyTimeout, CancelGrace = CancelGrace },
        () => Refuse(id, paths, out _));

    public CommandResult Eject(string id) => jobs.Start(
        new JobPlan("storage.eject", AllDrives, async context =>
        {
            if (source.Find(id) is not { } found) throw new JobFailedException("storage.notFound", "The drive was pulled out");
            if (found.Info.State != DriveInfoV3.Ejected) await EjectAsync(id, found.Drive, context.Token);
            return null;
        })
        { Timeout = TimeSpan.FromMinutes(30), CancelGrace = CancelGrace },
        () => source.Find(id) switch
        {
            null => NotFound(),
            { Info.State: DriveInfoV3.Preparing or DriveInfoV3.Unreadable } => NotReady(),
            _ => null
        });

    private async Task<object> CopyAsync(string id, IReadOnlyList<string> paths, bool fill, bool eject, JobContext context)
    {
        context.Report(new CopyProgress(id, "checking"));
        if (source.Find(id) is not { Drive: { Path: not null } drive }) throw new JobFailedException("storage.notFound", "The drive was pulled out");
        bool IsPluggedIn() => source.Find(id)?.Drive.Path == drive.Path;
        CopyPlan plan;
        try
        {
            plan = CopyPlan.Create(imageFolder(), paths, drive, DateTime.UtcNow, context.Token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !IsPluggedIn())
        {
            throw new JobFailedException("storage.notFound", "The drive was pulled out");
        }
        int noRoom = 0;
        if (plan.Room > drive.FreeBytes)
        {
            if (fill) noRoom = plan.Keep(plan.NewestWithin(drive.FreeBytes));
            if (!fill || plan.Files.Count == 0) throw new JobFailedException("storage.notEnoughSpace", $"Only {drive.FreeBytes} bytes are free");
        }

        var copy = new DriveCopy(id, plan, IsPluggedIn, () => drives.Flush(drive), isRigBusy, context);
        try
        {
            await copy.RunAsync();
        }
        catch
        {
            // What was copied stays, also when it was canceled
            TryFlush(drive);
            throw;
        }
        bool ejected = false;
        // Whoever comes back for it has to find it complete
        if (eject)
        {
            context.Report(new CopyProgress(id, "ejecting"));
            try
            {
                await EjectAsync(id, drive, context.Token);
                ejected = true;
            }
            catch (JobFailedException ex)
            {
                logWarning($"v3: the USB drive could not be ejected after copying: {ex.Message}");
            }
        }
        return new CopyResult(id, copy.Files, copy.Bytes, plan.Present, plan.TooLarge, noRoom, plan.Unreadable + copy.Failed, ejected);
    }

    private void TryFlush(UsbDrive drive)
    {
        try
        {
            drives.Flush(drive);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logWarning($"v3: the rest could not be written to the USB drive: {ex.Message}");
        }
    }

    private async Task EjectAsync(string id, UsbDrive drive, CancellationToken token)
    {
        // Nobody may be looking through it
        await oneReader.WaitAsync(token);
        source.SetEjecting(id, true);
        try
        {
            await drives.EjectAsync(drive, token);
            source.MarkEjected(id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (source.Find(id) == null) throw new JobFailedException("storage.notFound", "The drive was pulled out");
            throw new JobFailedException(ex is DriveNotEjectableException ? "storage.notEjectable" : "storage.inUse", ex.Message);
        }
        finally
        {
            source.SetEjecting(id, false);
            oneReader.Release();
        }
    }

    private CommandResult Refuse(string id, IReadOnlyList<string> paths, out UsbDrive drive)
    {
        drive = null;
        if (source.Find(id) is not { } found) return NotFound();
        drive = found.Drive;
        return found.Info.State switch
        {
            DriveInfoV3.ReadOnly => CommandResult.Failed(409, "storage.readOnly", "The drive cannot be written to"),
            not DriveInfoV3.Ready => NotReady(),
            _ when paths == null && !Directory.Exists(imageFolder()) =>
                CommandResult.Failed(409, "storage.noImageFolder", $"The image folder does not exist: {imageFolder()}"),
            _ => null
        };
    }

    private static CommandResult NotFound() => CommandResult.Failed(404, "storage.notFound", "There is no such drive");

    private static CommandResult NotReady() => CommandResult.Failed(409, "storage.notReady", "The drive is not mounted");
}
