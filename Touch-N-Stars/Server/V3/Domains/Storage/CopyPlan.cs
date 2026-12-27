using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace TouchNStars.Server.V3.Domains;

/// <param name="Folder">On the drive.</param>
internal sealed record PlannedFile(string Source, string Folder, string Name, long Size)
{
    public DateTime ChangedAt { get; init; }

    /// <summary>The largest usual unit in which a file system hands out room.</summary>
    public const long Cluster = 64 * 1024;

    /// <summary>What it takes on the drive, with its entry in the folder.</summary>
    public long Room => (Size / Cluster + 1) * Cluster;
}

/// <summary>Which files a copy to a drive brings there, and under which names. Only reads.</summary>
internal sealed class CopyPlan
{
    public const string FolderName = "Touch-N-Stars";

    /// <summary>What was changed later than this may still be written.</summary>
    public static readonly TimeSpan Settled = TimeSpan.FromSeconds(5);

    private const string Forbidden = "\\/:*?\"<>|";

    private readonly string imageFolder;
    private readonly string target;
    private readonly long largestFile;
    private readonly DateTime settledBefore;
    private readonly CancellationToken token;
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);

    /// <summary>What each folder on the drive has or gets: the size, or null for a name that belongs to a file of this plan.</summary>
    private readonly Dictionary<string, Dictionary<string, long?>> taken = new(StringComparer.OrdinalIgnoreCase);

    public List<PlannedFile> Files { get; private set; } = new();
    public long Bytes => Files.Sum(file => file.Size);

    /// <summary>What it takes on the drive.</summary>
    public long Room => Files.Sum(file => file.Room);
    public int Present { get; private set; }
    public int TooLarge { get; private set; }
    public int Unreadable { get; private set; }

    private CopyPlan(string imageFolder, UsbDrive drive, DateTime now, CancellationToken token)
    {
        this.imageFolder = imageFolder is { Length: > 0 } ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(imageFolder)) : null;
        target = Path.Combine(drive.Path, FolderName);
        largestFile = drive.LargestFile;
        settledBefore = now - Settled;
        this.token = token;
    }

    /// <param name="paths">Null for the whole image folder.</param>
    public static CopyPlan Create(string imageFolder, IReadOnlyList<string> paths, UsbDrive drive, DateTime now, CancellationToken token)
    {
        var plan = new CopyPlan(imageFolder, drive, now, token);
        foreach (string path in paths ?? [plan.imageFolder]) plan.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        return plan;
    }

    /// <summary>
    /// The newest files there is room for, and those first: whoever does not get everything wants the last night. Ends at
    /// the first one that does not fit, so that no night has gaps.
    /// </summary>
    public List<PlannedFile> NewestWithin(long room)
    {
        var chosen = new List<PlannedFile>();
        foreach (PlannedFile file in Files.OrderByDescending(file => file.ChangedAt).ThenBy(file => file.Source, StringComparer.Ordinal))
        {
            if ((room -= file.Room) < 0) break;
            chosen.Add(file);
        }
        return chosen;
    }

    /// <returns>How many files are left out.</returns>
    public int Keep(List<PlannedFile> files)
    {
        int before = Files.Count;
        Files = files;
        return before - files.Count;
    }

    public static bool IsWithin(string path, string folder)
    {
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        folder = Path.TrimEndingDirectorySeparator(folder);
        path = Path.TrimEndingDirectorySeparator(path);
        return path.Equals(folder, comparison) || path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, comparison);
    }

    private void Add(string path)
    {
        // The same place on the drive, whether it was chosen or comes with the whole folder
        string relative = imageFolder != null && IsWithin(path, imageFolder) ? Path.GetRelativePath(imageFolder, path) : Path.GetFileName(path);
        string folder = target;
        foreach (string part in relative.Split(Path.DirectorySeparatorChar)[..^1]) folder = Path.Combine(folder, SafeName(part));
        if (Directory.Exists(path))
        {
            AddFolder(new DirectoryInfo(path), relative == "." ? target : Path.Combine(folder, SafeName(Path.GetFileName(path))));
        }
        else if (File.Exists(path))
        {
            AddFile(new FileInfo(path), folder);
        }
        else
        {
            Unreadable++;
        }
    }

    private void AddFolder(DirectoryInfo source, string folder)
    {
        token.ThrowIfCancellationRequested();
        // The drive may be mounted below the image folder
        if (IsWithin(source.FullName, target)) return;
        FileSystemInfo[] entries;
        try
        {
            // Always the same order: with it files whose names differ only in what the drive cannot tell apart keep their numbers
            entries = source.GetFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Unreadable++;
            return;
        }
        foreach (FileSystemInfo entry in entries)
        {
            // A link can lead back to where it is
            if (entry.Name.StartsWith('.') || entry.Attributes.HasFlag(FileAttributes.Hidden) || entry.LinkTarget != null) continue;
            if (entry is DirectoryInfo below) AddFolder(below, Path.Combine(folder, SafeName(below.Name)));
            else AddFile((FileInfo)entry, folder);
        }
    }

    private void AddFile(FileInfo file, string folder)
    {
        long size;
        DateTime changedAt;
        try
        {
            changedAt = file.LastWriteTimeUtc;
            if (changedAt > settledBefore && changedAt <= settledBefore + Settled) return;
            size = file.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Unreadable++;
            return;
        }
        if (!seen.Add(file.FullName)) return;
        if (size > largestFile)
        {
            TooLarge++;
            return;
        }

        Dictionary<string, long?> names = NamesIn(folder);
        string safe = SafeName(file.Name);
        string name = safe;
        for (int number = 2; names.TryGetValue(name, out long? there); number++)
        {
            if (there == size)
            {
                // Only one file can be this one
                names[name] = null;
                Present++;
                return;
            }
            name = $"{Path.GetFileNameWithoutExtension(safe)} ({number}){Path.GetExtension(safe)}";
        }
        names[name] = null;
        Files.Add(new PlannedFile(file.FullName, folder, name, size) { ChangedAt = changedAt });
    }

    private Dictionary<string, long?> NamesIn(string folder)
    {
        if (taken.TryGetValue(folder, out Dictionary<string, long?> names)) return names;
        taken[folder] = names = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
        var there = new DirectoryInfo(folder);
        if (!there.Exists) return names;
        foreach (FileSystemInfo entry in there.GetFileSystemInfos())
        {
            if (!entry.Name.EndsWith(FileCopier.PartSuffix, StringComparison.Ordinal)) names[entry.Name] = entry is FileInfo file ? file.Length : -1;
        }
        return names;
    }

    /// <summary>A name every file system and Windows can have.</summary>
    internal static string SafeName(string name)
    {
        string safe = new string(name.Select(letter => char.IsControl(letter) || Forbidden.Contains(letter) ? '_' : letter).ToArray()).TrimEnd('.', ' ');
        return safe == "" ? "_" : safe;
    }
}
