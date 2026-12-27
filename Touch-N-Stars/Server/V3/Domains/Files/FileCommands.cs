using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>Copies and moves files between the folders of the computer and shows what is in an image.</summary>
internal sealed class FileCommands(Func<bool> isRigBusy, Jobs jobs)
{
    /// <summary>Not beside a copy to a USB drive: it would miss what is moved away.</summary>
    private static readonly string[] AllDrives = ["storage"];
    private static readonly TimeSpan Timeout = TimeSpan.FromDays(1);
    private static readonly TimeSpan CancelGrace = TimeSpan.FromMinutes(1);

    /// <summary>A page of the list asks for many at once.</summary>
    private readonly SemaphoreSlim fewReaders = new(2, 2);

    /// <summary>Set by the tests, which have only one drive.</summary>
    internal Action<string, string> MoveEntry { get; set; } = Directory.Move;

    public CommandResult Transfer(IReadOnlyList<string> paths, string target, bool move)
    {
        paths = paths.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).Distinct().ToArray();
        target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        return jobs.Start(
            new JobPlan(move ? "files.move" : "files.copy", AllDrives,
                async context => await new FileTransfer(paths, target, move, isRigBusy, context, MoveEntry).RunAsync())
            { Timeout = Timeout, CancelGrace = CancelGrace },
            () =>
            {
                if (!Directory.Exists(target)) return CommandResult.Failed(404, "files.notFound", $"There is no such folder: {target}");
                return paths.Any(path => CopyPlan.IsWithin(target, path))
                    ? CommandResult.Failed(409, "files.intoItself", "A folder cannot go into itself")
                    : null;
            });
    }

    /// <returns>Null if there is no such file.</returns>
    public ImageContent FindThumbnail(string path, int maxDimension)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return null;
        return new ImageContent($"\"{file.LastWriteTimeUtc.Ticks:x}-{file.Length:x}-{maxDimension}\"", async () =>
        {
            await fewReaders.WaitAsync();
            try
            {
                return await Task.Run(() => FileThumbnail.Render(path, maxDimension));
            }
            finally
            {
                fewReaders.Release();
            }
        });
    }
}
