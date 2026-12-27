using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TouchNStars.Server.V3.Domains;

/// <summary>Copies one file after the other. A file with its real name is complete, whatever happens.</summary>
/// <param name="isRigBusy">Whether something else needs the bus and the processor more.</param>
/// <param name="readsAhead">Reads on while the target writes. Only for a target on another device: on the same one it would get in its own way.</param>
internal sealed class FileCopier(Func<bool> isRigBusy, CancellationToken token, bool readsAhead = false)
{
    public const string PartSuffix = ".tns-part";
    private const int BlockSize = 1024 * 1024;

    /// <summary>Written for good after this much, so that the progress is true and the memory does not fill up.</summary>
    private const int FlushAfter = 64 * BlockSize;
    private const double BusyBytesPerSecond = 10e6;

    private readonly byte[] buffer = new byte[BlockSize];
    private long lastAsked;
    private volatile bool rigIsBusy;
    private Task ahead = Task.CompletedTask;

    /// <param name="size">The file is not copied if it has another one meanwhile.</param>
    /// <param name="progress">Gets the bytes of this file that are done.</param>
    /// <param name="next">The file that is copied after this one, if there is one.</param>
    /// <returns>False if the source could not be read. Whatever is wrong with the target is thrown.</returns>
    public async Task<bool> CopyAsync(string from, string folder, string name, long size, Action<long> progress, string next = null)
    {
        await ahead;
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
        bool complete = false, renamed = false;
        await using (source)
        {
            try
            {
                await using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1, useAsync: true))
                {
                    complete = await CopyAsync(source, target, progress) && target.Length == size;
                    if (next != null) ReadAhead(next, 0);
                    if (complete) target.Flush(flushToDisk: true);
                }
                if (complete) File.Move(part, to);
                renamed = complete;
            }
            finally
            {
                if (!renamed) TryDelete(part);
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
                ReadAhead(source.Name, done);
                target.Flush(flushToDisk: true);
                flushed = done;
                await ahead;
            }
            progress(done);
            await MakeWayAsync(length, started);
        }
    }

    /// <summary>Has the system read what is copied next, so that it is in memory when its turn comes. Reads no more than one flush writes.</summary>
    private void ReadAhead(string path, long offset)
    {
        if (!readsAhead || rigIsBusy) return;
        ahead = Task.Run(async () =>
        {
            try
            {
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, useAsync: true);
                file.Position = offset;
                byte[] unused = new byte[BlockSize];
                for (int read = 0, length = 1; read < FlushAfter && length > 0 && !rigIsBusy; read += length)
                    length = await file.ReadAsync(unused, token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                // Copying the file finds out itself
            }
        });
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

    /// <summary>The target cannot have a file of this name: too long, a character it does not allow, or the same as another one for it.</summary>
    public static bool IsNameRefused(Exception error)
    {
        const int exists = 17, invalid = 22, tooLong = 36;
        const int fileExists = unchecked((int)0x80070050), invalidName = unchecked((int)0x8007007B), alreadyExists = unchecked((int)0x800700B7);
        if (error is PathTooLongException) return true;
        return error is IOException && (OperatingSystem.IsWindows()
            ? error.HResult is fileExists or invalidName or alreadyExists
            : error.HResult is exists or invalid or tooLong);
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
