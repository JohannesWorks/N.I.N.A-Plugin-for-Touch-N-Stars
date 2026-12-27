using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

internal sealed record CopyProgress(
    [property: JsonPropertyName("drive")] string Drive,
    [property: JsonPropertyName("step")] string Step)
{
    [JsonPropertyName("files")] public int? Files { get; init; }
    [JsonPropertyName("totalFiles")] public int? TotalFiles { get; init; }
    [JsonPropertyName("bytes")] public long? Bytes { get; init; }
    [JsonPropertyName("totalBytes")] public long? TotalBytes { get; init; }
    [JsonPropertyName("name")] public string Name { get; init; }
}

/// <summary>Brings the files of a plan to the drive. A file with its real name is complete, whatever happens.</summary>
/// <param name="isPluggedIn">Asked before every file: where a drive was mounted there may be a folder of the system, and it would fill the SD card.</param>
/// <param name="flush">Writes everything to the drive that is outstanding, also the names of the files.</param>
/// <param name="isRigBusy">Whether something else needs the bus and the processor more.</param>
internal sealed class DriveCopy(string drive, CopyPlan plan, Func<bool> isPluggedIn, Action flush, Func<bool> isRigBusy, JobContext context)
{
    /// <summary>So much is copied again at most after the drive was pulled out: the name of a file is written later than its content.</summary>
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(500);

    private readonly FileCopier copier = new(isRigBusy, context.Token, readsAhead: true);
    private readonly long totalBytes = plan.Bytes;
    private long lastFlush = Stopwatch.GetTimestamp();
    private long lastReport;

    public int Files { get; private set; }
    public long Bytes { get; private set; }
    public int Failed { get; private set; }

    public async Task RunAsync()
    {
        string folder = null;
        for (int i = 0; i < plan.Files.Count; i++)
        {
            PlannedFile file = plan.Files[i];
            string next = i + 1 < plan.Files.Count ? plan.Files[i + 1].Source : null;
            context.Token.ThrowIfCancellationRequested();
            Report(file, Bytes, now: folder == null);
            try
            {
                if (!isPluggedIn()) throw PulledOut();
                if (folder != file.Folder) PrepareFolder(folder = file.Folder);
                if (await TryCopyAsync(file, next))
                {
                    Files++;
                    Bytes += file.Size;
                }
                else
                {
                    Failed++;
                }
                if (Stopwatch.GetElapsedTime(lastFlush) < FlushInterval) continue;
                flush();
                lastFlush = Stopwatch.GetTimestamp();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw await ExplainAsync(ex);
            }
        }
        try
        {
            flush();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw await ExplainAsync(ex);
        }
    }

    private async Task<bool> TryCopyAsync(PlannedFile file, string next)
    {
        try
        {
            return await copier.CopyAsync(file.Source, file.Folder, file.Name, file.Size, done => Report(file, Bytes + done), next);
        }
        catch (IOException ex) when (FileCopier.IsNameRefused(ex))
        {
            return false;
        }
    }

    private static void PrepareFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        foreach (string rest in Directory.GetFiles(folder, "*" + FileCopier.PartSuffix)) File.Delete(rest);
    }

    private void Report(PlannedFile file, long bytes, bool now = false)
    {
        if (!now && Stopwatch.GetElapsedTime(lastReport) < ReportInterval) return;
        lastReport = Stopwatch.GetTimestamp();
        context.Report(new CopyProgress(drive, "copying")
        {
            Files = Files, TotalFiles = plan.Files.Count, Bytes = bytes, TotalBytes = totalBytes, Name = Path.GetFileName(file.Source)
        });
    }

    private static JobFailedException PulledOut() => new("storage.notFound", "The drive was pulled out");

    private async Task<Exception> ExplainAsync(Exception error)
    {
        // The system needs a moment to notice that it is gone
        for (int i = 0; i < 6; i++)
        {
            if (!isPluggedIn()) return PulledOut();
            if (FileCopier.IsFull(error)) return new JobFailedException("storage.notEnoughSpace", "The drive is full");
            await Task.Delay(500, context.Token);
        }
        return FileCopier.IsReadOnly(error) ? new JobFailedException("storage.readOnly", error.Message) : error;
    }
}
