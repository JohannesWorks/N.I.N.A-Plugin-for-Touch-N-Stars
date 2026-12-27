using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TouchNStars.Server.V3.Domains;

/// <summary>Copies one file after the other. A file with its real name is complete, whatever happens.</summary>
/// <param name="isRigBusy">Whether something else needs the bus and the processor more.</param>
internal sealed class FileCopier(Func<bool> isRigBusy, CancellationToken token)
{
    public const string PartSuffix = ".tns-part";
    private const int BlockSize = 1024 * 1024;

    /// <summary>Written for good after this much, so that the progress is true and the memory does not fill up.</summary>
    private const int FlushAfter = 64 * BlockSize;
    private const double BusyBytesPerSecond = 10e6;

    private readonly byte[] buffer = new byte[BlockSize];
    private long lastAsked;
    private bool rigIsBusy;

    /// <param name="size">The file is not copied if it has another one meanwhile.</param>
    /// <param name="progress">Gets the bytes of this file that are done.</param>
    /// <returns>False if the source could not be read. Whatever is wrong with the target is thrown.</returns>
    public async Task<bool> CopyAsync(string from, string folder, string name, long size, Action<long> progress)
    {
        FileStream source;
        DateTime changedAt;
        try
        {
            source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, useAsync: true);
            changedAt = File.GetLastWriteTimeUtc(from);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        string part = Path.Combine(folder, $".{name}{PartSuffix}");
        string to = Path.Combine(folder, name);
        bool complete = false;
        await using (source)
        {
            try
            {
                await using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1, useAsync: true))
                {
                    complete = await CopyAsync(source, target, progress) && target.Length == size;
                    if (complete) target.Flush(flushToDisk: true);
                }
                if (complete) File.Move(part, to);
            }
            finally
            {
                if (!complete) TryDelete(part);
            }
        }
        if (complete) TrySetTime(to, changedAt);
        return complete;
    }

    private async Task<bool> CopyAsync(FileStream source, FileStream target, Action<long> progress)
    {
        long done = 0, flushed = 0;
        while (true)
        {
            long started = Stopwatch.GetTimestamp();
            int length;
            try
            {
                length = await source.ReadAsync(buffer, token);
            }
            catch (IOException)
            {
                return false;
            }
            if (length == 0) return true;
            await target.WriteAsync(buffer.AsMemory(0, length), token);
            done += length;
            if (done - flushed >= FlushAfter)
            {
                target.Flush(flushToDisk: true);
                flushed = done;
            }
            progress(done);
            await MakeWayAsync(length, started);
        }
    }

    private async Task MakeWayAsync(int length, long started)
    {
        if (Stopwatch.GetElapsedTime(lastAsked) > TimeSpan.FromSeconds(1))
        {
            rigIsBusy = isRigBusy();
            lastAsked = Stopwatch.GetTimestamp();
        }
        TimeSpan rest = TimeSpan.FromSeconds(length / BusyBytesPerSecond) - Stopwatch.GetElapsedTime(started);
        if (rigIsBusy && rest > TimeSpan.Zero) await Task.Delay(rest, token);
    }

    public static bool IsFull(Exception error)
    {
        const int noSpaceLeft = 28;
        const int diskFull = unchecked((int)0x80070070);
        return error.HResult == (OperatingSystem.IsWindows() ? diskFull : noSpaceLeft);
    }

    public static bool IsReadOnly(Exception error)
    {
        const int readOnlyFileSystem = 30;
        return error is UnauthorizedAccessException || (!OperatingSystem.IsWindows() && error.HResult == readOnlyFileSystem);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next copy removes it
        }
    }

    private static void TrySetTime(string path, DateTime time)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, time);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Only a comfort
        }
    }
}
