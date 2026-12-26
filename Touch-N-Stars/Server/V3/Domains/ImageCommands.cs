using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using NINA.Image.Interfaces;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>A picture to be sent: what identifies its content, and how to make it.</summary>
internal sealed record ImageContent(string ETag, Func<Task<byte[]>> RenderAsync);

internal sealed record ImageList([property: JsonPropertyName("images")] IReadOnlyList<SavedImage> Images);

/// <summary>Statistics of a raw picture, with the names of the ninaAPI. An unknown value is null.</summary>
internal sealed record PictureStatistics
{
    internal sealed record Bin(double X, double Y);

    public int Width { get; init; }
    public int Height { get; init; }
    public int BitDepth { get; init; }
    public bool IsBayered { get; init; }
    public double Mean { get; init; }
    public double Median { get; init; }
    public double StDev { get; init; }
    public double MedianAbsoluteDeviation { get; init; }
    public int Min { get; init; }
    public long MinOccurrences { get; init; }
    public int Max { get; init; }
    public long MaxOccurrences { get; init; }
    public int? Gain { get; init; }
    public int? Offset { get; init; }
    public IReadOnlyList<Bin> Histogram { get; init; }

    public static async Task<PictureStatistics> OfAsync(IImageData data)
    {
        IImageStatistics statistics = await data.Statistics;
        return new PictureStatistics
        {
            Width = data.Properties.Width,
            Height = data.Properties.Height,
            BitDepth = data.Properties.BitDepth,
            IsBayered = data.Properties.IsBayered,
            Mean = statistics.Mean,
            Median = statistics.Median,
            StDev = statistics.StDev,
            MedianAbsoluteDeviation = statistics.MedianAbsoluteDeviation,
            Min = statistics.Min,
            MinOccurrences = statistics.MinOccurrences,
            Max = statistics.Max,
            MaxOccurrences = statistics.MaxOccurrences,
            Gain = SavedImage.Known(data.MetaData?.Camera?.Gain),
            Offset = SavedImage.Known(data.MetaData?.Camera?.Offset),
            Histogram = statistics.Histogram?.Select(point => new Bin(point.X, point.Y)).ToArray()
        };
    }
}

/// <summary>The images NINA has saved in this session and the pictures in memory: showing, solving, renaming, deleting.</summary>
internal sealed class ImageCommands
{
    private const string Area = "images";
    public const string SolveJob = Area + ".solve";

    /// <summary>The app shows them in lists of three to six columns.</summary>
    private const int ThumbnailSize = 256;
    private const int ThumbnailQuality = 80;

    /// <summary>About a thousand.</summary>
    private const long ThumbnailBytes = 16 * 1024 * 1024;

    /// <summary>Some twenty that fill a screen.</summary>
    private const long ImageBytes = 32 * 1024 * 1024;

    /// <summary>Each waiting one holds the picture NINA shows.</summary>
    private const int MaximumThumbnailsInWork = 3;

    /// <summary>For reading a file, which may be on a drive in the network that is gone.</summary>
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(30);

    /// <summary>Less than what a client waits for its answer.</summary>
    private static readonly TimeSpan WaitForReading = TimeSpan.FromSeconds(8);

    /// <summary>The solvers have limits of their own; a blind solve comes on top.</summary>
    private static readonly TimeSpan SolveTimeout = TimeSpan.FromMinutes(15);

    private readonly ImagesSource images;
    private readonly PictureRenderer renderer;
    private readonly PictureSolver solver;
    private readonly Jobs jobs;
    private readonly Action<string> logWarning;
    private readonly SemaphoreSlim one;

    /// <summary>For the files: Windows refuses to rename or delete one that is just being read.</summary>
    private readonly SemaphoreSlim files = new(1, 1);
    private int thumbnailsInWork;
    private readonly RenderCache rendered;
    private readonly RenderCache thumbnails;

    public ImageCommands(ImagesSource images, PictureRenderer renderer, PictureSolver solver, Jobs jobs, SemaphoreSlim oneRendering, Action<string> logWarning)
    {
        one = oneRendering;
        this.images = images;
        this.renderer = renderer;
        this.solver = solver;
        this.jobs = jobs;
        this.logWarning = logWarning;
        rendered = new RenderCache(one, ImageBytes);
        thumbnails = new RenderCache(one, ThumbnailBytes);
        images.WhenSaved = (file, shown) => _ = MakeThumbnailAsync(file, shown);
    }

    public ImageList List() => new(images.Saved.Select(file => file.Info).ToArray());

    /// <summary>Null if there is none, or not any more.</summary>
    public ImageContent Find(string id, int? maxDimension, int quality)
    {
        PictureRenderer.Look look = renderer.ReadLook();
        string key = $"{id} {maxDimension} {quality} {look}";
        Func<Task<byte[]>> render;
        if (images.Pictures.Find(id) != null) render = () => renderer.RenderAsync(DataOf(id), look, maxDimension, quality);
        else if (images.FindSaved(id) != null) render = () => RenderSavedAsync(id, look, maxDimension, quality);
        else return null;
        return new ImageContent(Tag(key), () => rendered.GetAsync(key, render));
    }

    /// <summary>Never changes, whatever NINA is set to later.</summary>
    public ImageContent FindThumbnail(string id)
    {
        if (images.FindSaved(id) == null) return null;
        return new ImageContent(Tag($"{id} thumbnail"),
            () => thumbnails.GetAsync(id, () => RenderSavedAsync(id, renderer.ReadLook(), ThumbnailSize, ThumbnailQuality)));
    }

    public async Task<CommandResult> StatisticsAsync(string id) => images.Pictures.Find(id) is { } picture
        ? new CommandResult(200, await PictureStatistics.OfAsync(picture.Data).ConfigureAwait(false))
        : NotFound("There is no such picture in memory");

    public CommandResult Solve(string id)
    {
        if (images.Pictures.Find(id) is not { } picture) return NotFound("There is no such picture in memory");
        return jobs.Start(new JobPlan(SolveJob, [Area], async job => await solver.SolveAsync(picture, job.Token).ConfigureAwait(false))
        {
            Timeout = SolveTimeout
        }, () => PictureSolver.Refuse(picture));
    }

    /// <summary>Puts something in front of the name of the file, such as BAD_.</summary>
    public Task<CommandResult> RenameAsync(string id, string prefix) => ChangeAsync(id, file =>
    {
        if (!File.Exists(file.Path)) return NotFound("The file of this image is gone");
        string name = prefix + Path.GetFileName(file.Path);
        string path = Path.Combine(Path.GetDirectoryName(file.Path)!, name);
        if (File.Exists(path)) return CommandResult.Failed(409, $"{Area}.fileExists", $"There is already a file {name}");
        File.Move(file.Path, path);
        images.Replace(id, file with { Path = path, Info = file.Info with { Filename = name } });
        return Devices.Done;
    });

    /// <summary>Deletes the file and takes the image off the list, also if somebody else has deleted the file already.</summary>
    public Task<CommandResult> DeleteAsync(string id) => ChangeAsync(id, file =>
    {
        if (File.Exists(file.Path)) File.Delete(file.Path);
        images.Replace(id, null);
        return Devices.Done;
    });

    private async Task<CommandResult> ChangeAsync(string id, Func<SavedFile, CommandResult> change)
    {
        if (!await files.WaitAsync(WaitForReading).ConfigureAwait(false)) return Jobs.Busy(Area, "The file of a picture is being read");
        try
        {
            return images.FindSaved(id) is { Path: not null } file ? change(file) : NotFound();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CommandResult.Failed(500, $"{Area}.failed", ex.Message);
        }
        finally
        {
            files.Release();
        }
    }

    /// <summary>Only asked for when it is its turn: another picture may have taken its place in the memory.</summary>
    private IImageData DataOf(string id) => images.Pictures.Find(id)?.Data ?? throw new FileNotFoundException();

    private async Task<byte[]> RenderSavedAsync(string id, PictureRenderer.Look look, int? maxDimension, int quality)
    {
        IImageData data;
        await files.WaitAsync().ConfigureAwait(false);
        try
        {
            // It may have been renamed or deleted while others were rendered
            data = await renderer.ReadFileAsync(images.FindSaved(id)?.Path ?? throw new FileNotFoundException()).WaitAsync(ReadLimit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new RenderBusyException();
        }
        finally
        {
            files.Release();
        }
        return await renderer.RenderSavedAsync(data, look, maxDimension, quality).ConfigureAwait(false);
    }

    public static CommandResult NotFound(string message = "There is no such image") => CommandResult.Failed(404, $"{Area}.notFound", message);

    /// <summary>From what NINA shows of it anyway: reading the file again would take a Raspberry Pi seconds for each.</summary>
    private async Task MakeThumbnailAsync(SavedFile file, BitmapSource shown)
    {
        if (shown == null) return;
        try
        {
            // The others are made of the file once somebody asks for them
            if (Interlocked.Increment(ref thumbnailsInWork) > MaximumThumbnailsInWork) return;
            await thumbnails.GetAsync(file.Id, () => Task.FromResult(PictureRenderer.Encode(shown, ThumbnailSize, ThumbnailQuality))).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // It is made of the file once somebody asks for it
            logWarning($"v3: the thumbnail of {file.Info.Filename} could not be made: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref thumbnailsInWork);
        }
    }

    private static string Tag(string key) => $"\"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32]}\"";
}
