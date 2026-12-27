using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

internal sealed record TransferProgress(
    [property: JsonPropertyName("files")] int Files,
    [property: JsonPropertyName("totalFiles")] int TotalFiles,
    [property: JsonPropertyName("bytes")] long Bytes,
    [property: JsonPropertyName("totalBytes")] long TotalBytes,
    [property: JsonPropertyName("name")] string Name);

internal sealed record TransferResult([property: JsonPropertyName("done")] int Done, [property: JsonPropertyName("failed")] int Failed);

/// <summary>
/// Copies or moves files and folders into another folder. Overwrites nothing. Within a drive a move only changes the names.
/// To another drive it copies everything first, and deletes the originals when that has been written for good.
/// </summary>
/// <param name="moveEntry">Fails if the target is on another drive.</param>
internal sealed class FileTransfer(
    IReadOnlyList<string> paths, string target, bool move, Func<bool> isRigBusy, JobContext context, Action<string, string> moveEntry)
{
    private sealed record Item(string Source, string Folder, string Name, long Size, DateTime ChangedAt);

    /// <summary>A chosen file or folder that has to be copied.</summary>
    private sealed class Entry
    {
        public string Path { get; init; }
        public List<string> Folders { get; } = new();
        public List<Item> Items { get; } = new();
        public bool Failed { get; set; }
    }

    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(500);

    private readonly FileCopier copier = new(isRigBusy, context.Token);
    private readonly HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
    private long lastReport;

    public async Task<TransferResult> RunAsync()
    {
        try
        {
            foreach (string name in Directory.EnumerateFileSystemEntries(target).Select(Path.GetFileName)) names.Add(name);
            return await TransferAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (FileCopier.IsFull(ex)) throw NotEnoughSpace();
            if (FileCopier.IsReadOnly(ex)) throw new JobFailedException("files.readOnly", ex.Message);
            throw;
        }
    }

    private async Task<TransferResult> TransferAsync()
    {
        int failed = 0;
        var entries = new List<Entry>();
        foreach (string path in paths)
        {
            context.Token.ThrowIfCancellationRequested();
            if (move && SamePath(Path.GetDirectoryName(path), target)) continue;
            bool isFolder = Directory.Exists(path);
            if (!isFolder && !File.Exists(path))
            {
                failed++;
                continue;
            }
            string name = FreeName(Path.GetFileName(path), isFolder);
            if (move && TryMove(path, Path.Combine(target, name), out bool isRefused))
            {
                if (isRefused) failed++;
                continue;
            }
            entries.Add(Read(path, name, isFolder));
        }
        if (entries.Count > 0) await CopyAsync(entries);
        return new TransferResult(paths.Count - failed - entries.Count(entry => entry.Failed), failed + entries.Count(entry => entry.Failed));
    }

    /// <returns>False if it is on another drive.</returns>
    private bool TryMove(string from, string to, out bool isRefused)
    {
        isRefused = false;
        try
        {
            moveEntry(from, to);
        }
        catch (IOException ex) when (IsOtherDrive(ex, from))
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            isRefused = true;
        }
        return true;
    }

    private bool IsOtherDrive(IOException error, string from)
    {
        const int crossDevice = 18;
        const int notSameDevice = unchecked((int)0x80070011);
        if (!OperatingSystem.IsWindows()) return error.HResult == crossDevice;
        return error.HResult == notSameDevice || !SamePath(Path.GetPathRoot(from), Path.GetPathRoot(target));
    }

    private Entry Read(string path, string name, bool isFolder)
    {
        var entry = new Entry { Path = path };
        FileSystemInfo info = isFolder ? new DirectoryInfo(path) : new FileInfo(path);
        if (info.LinkTarget != null) entry.Failed = true;
        else if (info is DirectoryInfo folder) ReadFolder(entry, folder, Path.Combine(target, name));
        else entry.Items.Add(ItemOf((FileInfo)info, target, name));
        return entry;
    }

    private static Item ItemOf(FileInfo file, string folder, string name) => new(file.FullName, folder, name, file.Length, file.LastWriteTimeUtc);

    private void ReadFolder(Entry entry, DirectoryInfo source, string folder)
    {
        context.Token.ThrowIfCancellationRequested();
        entry.Folders.Add(folder);
        FileSystemInfo[] below;
        try
        {
            below = source.GetFileSystemInfos();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            entry.Failed = true;
            return;
        }
        foreach (FileSystemInfo info in below)
        {
            // A link can lead back to where it is. It is not copied, so the original has to stay
            if (info.LinkTarget != null) entry.Failed = true;
            else if (info is DirectoryInfo next) ReadFolder(entry, next, Path.Combine(folder, next.Name));
            else entry.Items.Add(ItemOf((FileInfo)info, folder, info.Name));
        }
    }

    private async Task CopyAsync(List<Entry> entries)
    {
        long totalBytes = entries.Sum(entry => entry.Items.Sum(item => item.Size));
        int totalFiles = entries.Sum(entry => entry.Items.Count);
        if (FreeBytes() is { } free && totalBytes > free) throw NotEnoughSpace();

        int files = 0;
        long bytes = 0;
        foreach (Entry entry in entries)
        {
            string[] refused = entry.Folders.Where(folder => !TryCreate(folder)).ToArray();
            if (refused.Length > 0) entry.Failed = true;
            foreach (Item item in entry.Items)
            {
                context.Token.ThrowIfCancellationRequested();
                Report(item, bytes);
                if (refused.Contains(item.Folder) || !await CopyItemAsync(item, done => Report(item, bytes + done))) entry.Failed = true;
                files++;
                bytes += item.Size;
            }
        }
        if (OperatingSystem.IsLinux()) LinuxUsbDrives.FlushFileSystem(target);
        if (move) entries.Where(entry => !entry.Failed).ToList().ForEach(Remove);

        void Report(Item item, long done)
        {
            if (lastReport != 0 && Stopwatch.GetElapsedTime(lastReport) < ReportInterval) return;
            lastReport = Stopwatch.GetTimestamp();
            context.Report(new TransferProgress(files, totalFiles, done, totalBytes, item.Name));
        }
    }

    /// <returns>False if the target cannot have a folder of this name.</returns>
    private static bool TryCreate(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            return true;
        }
        catch (IOException ex) when (FileCopier.IsNameRefused(ex))
        {
            return false;
        }
    }

    private async Task<bool> CopyItemAsync(Item item, Action<long> progress)
    {
        try
        {
            return await copier.CopyAsync(item.Source, item.Folder, item.Name, item.Size, progress);
        }
        catch (IOException ex) when (FileCopier.IsNameRefused(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// Only what was copied, and as it was copied: that can be hours ago. A folder may have got something new meanwhile, and a
    /// file may have been written again.
    /// </summary>
    private static void Remove(Entry entry)
    {
        try
        {
            foreach (Item item in entry.Items)
            {
                if (IsUnchanged(item)) File.Delete(item.Source);
                else entry.Failed = true;
            }
            if (!entry.Failed && Directory.Exists(entry.Path)) RemoveEmpty(entry.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            entry.Failed = true;
        }
    }

    private static bool IsUnchanged(Item item)
    {
        // Fails while somebody has it open to write; Windows tells the size of such a file only afterwards
        using var file = new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.Read);
        return file.Length == item.Size && File.GetLastWriteTimeUtc(item.Source) == item.ChangedAt;
    }

    private static void RemoveEmpty(string folder)
    {
        foreach (string below in Directory.GetDirectories(folder)) RemoveEmpty(below);
        Directory.Delete(folder);
    }

    private long? FreeBytes()
    {
        try
        {
            return new DriveInfo(target).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // E.g. a folder in the network: it says so itself when it is full
            return null;
        }
    }

    private string FreeName(string name, bool isFolder)
    {
        string first = isFolder ? name : Path.GetFileNameWithoutExtension(name);
        string last = isFolder ? "" : Path.GetExtension(name);
        string free = name;
        for (int number = 2; !names.Add(free); number++) free = $"{first} ({number}){last}";
        return free;
    }

    private static bool SamePath(string one, string other) =>
        one != null && other != null && CopyPlan.IsWithin(one, other) && CopyPlan.IsWithin(other, one);

    private static JobFailedException NotEnoughSpace() => new("files.notEnoughSpace", "There is not enough room for it");
}
