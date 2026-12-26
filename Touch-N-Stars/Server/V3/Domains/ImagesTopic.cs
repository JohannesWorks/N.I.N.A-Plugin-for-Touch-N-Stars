using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using NINA.Core.Model;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using NINA.WPF.Base.Interfaces.ViewModel;
using NINA.WPF.Base.Model;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>The <c>images</c> topic.</summary>
internal sealed record ImagesTopic(
    [property: JsonPropertyName("count")] long Count,
    [property: JsonPropertyName("last")] SavedImage Last)
{
    /// <summary>What NINA has shown last, saved or not.</summary>
    [JsonPropertyName("prepared")] public PreparedPicture Prepared { get; init; }

    /// <summary>Goes up when an image was deleted or renamed. Null as long as none was.</summary>
    [JsonPropertyName("revision")] public int? Revision { get; init; }
}

internal sealed record PreparedPicture([property: JsonPropertyName("id")] string Id, [property: JsonPropertyName("date")] DateTime Date);

/// <summary>An image NINA has saved, in the topic and in the event <c>saved</c>. The fields of the ninaAPI, without NaN.</summary>
internal sealed record SavedImage
{
    /// <summary>Null for one saved before the plugin was started.</summary>
    [JsonPropertyName("number")] public long? Number { get; init; }
    public DateTime Date { get; init; }
    public string Filename { get; init; }
    public string ImageType { get; init; }
    public string TargetName { get; init; }
    public string Filter { get; init; }
    public double? ExposureTime { get; init; }
    public string CameraName { get; init; }
    public double? Temperature { get; init; }
    public int? Gain { get; init; }
    public int? Offset { get; init; }
    public string TelescopeName { get; init; }
    public double? FocalLength { get; init; }
    public int? FocuserPosition { get; init; }
    public double? FocuserTemperature { get; init; }
    public string RmsText { get; init; }
    public int? Stars { get; init; }
    public double? HFR { get; init; }
    public double? HFRStDev { get; init; }
    public double? Mean { get; init; }
    public double? Median { get; init; }
    public double? StDev { get; init; }
    public int? Min { get; init; }
    public int? Max { get; init; }
    public bool IsBayered { get; init; }

    public static SavedImage From(ImageSavedEventArgs e, long number, DateTime date) => new()
    {
        Number = number,
        Date = date,
        Filename = e.PathToImage == null ? null : Path.GetFileName(e.PathToImage.LocalPath),
        ImageType = Text(e.MetaData?.Image?.ImageType),
        TargetName = Text(e.MetaData?.Target?.Name),
        Filter = Text(e.Filter),
        ExposureTime = Finite(e.Duration),
        CameraName = Text(e.MetaData?.Camera?.Name),
        Temperature = Finite(e.MetaData?.Camera?.Temperature),
        Gain = Known(e.MetaData?.Camera?.Gain),
        Offset = Known(e.MetaData?.Camera?.Offset),
        TelescopeName = Text(e.MetaData?.Telescope?.Name),
        FocalLength = Finite(e.MetaData?.Telescope?.FocalLength),
        FocuserPosition = e.MetaData?.Focuser?.Position,
        FocuserTemperature = Finite(e.MetaData?.Focuser?.Temperature),
        RmsText = Text(e.MetaData?.Image?.RecordedRMS?.TotalText),
        Stars = Known(e.StarDetectionAnalysis?.DetectedStars),
        HFR = Finite(e.StarDetectionAnalysis?.HFR),
        HFRStDev = Finite(e.StarDetectionAnalysis?.HFRStDev),
        Mean = Finite(e.Statistics?.Mean),
        Median = Finite(e.Statistics?.Median),
        StDev = Finite(e.Statistics?.StDev),
        Min = e.Statistics?.Min,
        Max = e.Statistics?.Max,
        IsBayered = e.IsBayered
    };

    /// <summary>What NINA's own history still knows of it.</summary>
    public static SavedImage From(ImageHistoryPoint point) => new()
    {
        Date = point.dateTime,
        Filename = Text(point.Filename),
        ImageType = Text(point.Type),
        TargetName = Text(point.Target?.Name),
        Filter = Text(point.Filter),
        ExposureTime = Finite(point.Duration),
        // 0 stands for not known, too. The temperature may also be that of the weather station.
        FocuserPosition = point.FocuserPosition > 0 ? point.FocuserPosition : null,
        RmsText = Text(point.RmsText),
        Stars = point.Stars > 0 ? point.Stars : null,
        HFR = point.HFR > 0 ? Finite(point.HFR) : null,
        Mean = Finite(point.Mean),
        Median = Finite(point.Median),
        StDev = Finite(point.StDev),
        Min = point.Statistics?.Min,
        Max = point.Statistics?.Max,
        IsBayered = point.IsBayered
    };

    private static string Text(string text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static double? Finite(double? value) => value is { } number && double.IsFinite(number) ? number : null;

    /// <summary>NINA uses -1 for a value the camera does not have.</summary>
    private static int? Known(int? value) => value >= 0 ? value : null;
}

/// <summary>An image of this session with its file.</summary>
internal sealed record SavedFile(string Id, SavedImage Info, string Path);

/// <summary>What became of a picture NINA was asked to save.</summary>
internal sealed record SaveResult(
    [property: JsonPropertyName("number")] long Number,
    [property: JsonPropertyName("filename")] string Filename);

/// <summary>
/// Feeds the <c>images</c> topic and raises <c>saved</c> for every image. Knows the images of this session and the pictures
/// in memory.
/// </summary>
internal sealed class ImagesSource : ITopicSource
{
    private const string Topic = "images";

    /// <summary>NINA itself gives up writing after 5 minutes, but other plugins may work on the image before.</summary>
    private static readonly TimeSpan SaveTimeout = TimeSpan.FromMinutes(10);

    private readonly IImageSaveMediator images;
    private readonly IImagingMediator imaging;
    private readonly IImageHistoryVM history;
    private readonly LiveState state;
    private readonly Action<string> logWarning;
    private readonly TimeProvider time;
    private readonly PollingSource source;
    private readonly object gate = new();
    private readonly List<SavedFile> saved = new();
    private readonly Dictionary<ImageMetaData, TaskCompletionSource<SaveResult>> saving = new(ReferenceEqualityComparer.Instance);
    private ImagesTopic topic = new(0, null);
    private int subscribed;
    private bool lookedBack;
    private bool disposed;

    public ImagesSource(IImageSaveMediator images, IImagingMediator imaging, IImageHistoryVM history, LiveState state, Action<string> logWarning, TimeProvider time = null)
    {
        this.images = images;
        this.imaging = imaging;
        this.history = history;
        this.state = state;
        this.logWarning = logWarning;
        this.time = time ?? TimeProvider.System;
        source = new PollingSource(Topic, Read, state, logWarning, time);
        Pictures = new PictureStore(state.Session, this.time);
    }

    public PictureStore Pictures { get; }

    /// <summary>Told of every saved image with the picture NINA shows of it, which may be null. Not on a thread NINA waits for.</summary>
    public Action<SavedFile, BitmapSource> WhenSaved { get; set; }

    /// <summary>The oldest first.</summary>
    public SavedFile[] Saved
    {
        get
        {
            lock (gate) return saved.ToArray();
        }
    }

    public SavedFile FindSaved(string id)
    {
        lock (gate) return saved.Find(file => file.Id == id);
    }

    /// <summary>Hands a picture to NINA to be saved.</summary>
    /// <param name="prepared">NINA waits for it before it writes the file.</param>
    /// <returns>Once NINA has taken it, with a task for the outcome.</returns>
    public async Task<Task<SaveResult>> SaveAsync(
        IImageData data, Task<IRenderedImage> prepared, IProgress<ApplicationStatus> progress, CancellationToken token)
    {
        var outcome = new TaskCompletionSource<SaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate) saving[data.MetaData] = outcome;
        try
        {
            await images.Enqueue(data, prepared, progress, token).ConfigureAwait(false);
        }
        catch
        {
            lock (gate) saving.Remove(data.MetaData);
            throw;
        }
        return WaitAsync();

        async Task<SaveResult> WaitAsync()
        {
            try
            {
                return await outcome.Task.WaitAsync(SaveTimeout, time).ConfigureAwait(false);
            }
            finally
            {
                lock (gate) saving.Remove(data.MetaData);
            }
        }
    }

    /// <param name="file">Null once it was deleted.</param>
    public void Replace(string id, SavedFile file)
    {
        lock (gate)
        {
            int index = saved.FindIndex(known => known.Id == id);
            if (index < 0) return;
            if (file == null) saved.RemoveAt(index);
            else saved[index] = file;
            // The last image stays the last one, also if its file is gone
            SavedImage last = file != null && file.Info.Number == topic.Last?.Number ? file.Info : topic.Last;
            topic = topic with { Last = last, Revision = (topic.Revision ?? 0) + 1 };
        }
    }

    public void Start()
    {
        try
        {
            Subscribe();
        }
        catch (Exception)
        {
            // The poll tries again and reports it
        }
        source.Start();
    }

    public void Dispose()
    {
        source.Dispose();
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (subscribed == 0) return;
        }
        Unsubscribe(() => images.ImageSaved -= OnSaved);
        Unsubscribe(() => images.ImageSaveFailed -= OnSaveFailed);
        Unsubscribe(() => imaging.ImagePrepared -= OnPrepared);
    }

    private void Unsubscribe(Action leave)
    {
        try
        {
            leave();
        }
        catch (Exception ex)
        {
            logWarning($"v3: the topic '{Topic}' could not be unregistered: {ex}");
        }
    }

    private void Subscribe()
    {
        lock (gate)
        {
            if (disposed) return;
            // Goes on where it failed the last time: NINA creates the two at different moments
            for (; subscribed < 3; subscribed++)
            {
                switch (subscribed)
                {
                    case 0: images.ImageSaved += OnSaved; break;
                    case 1: images.ImageSaveFailed += OnSaveFailed; break;
                    case 2: imaging.ImagePrepared += OnPrepared; break;
                }
            }
        }
    }

    /// <summary>The poll is only there to subscribe if that was not possible yet, and to look back once.</summary>
    private Task<object> Read()
    {
        Subscribe();
        if (!lookedBack)
        {
            SavedImage last = FindLast();
            lookedBack = true;
            lock (gate)
            {
                if (topic.Last == null && last != null) topic = topic with { Last = last };
            }
        }
        lock (gate) return Task.FromResult<object>(topic);
    }

    /// <summary>The one saved last before the plugin was started.</summary>
    private SavedImage FindLast()
    {
        try
        {
            var saved = history?.ObservableImageHistory;
            return saved is { Count: > 0 } ? SavedImage.From(saved[^1]) : null;
        }
        catch (Exception ex)
        {
            // Such as a history that is just being cleared. Not worth an error: the next image is the last one anyway.
            logWarning($"v3: the last image could not be read: {ex.Message}");
            return null;
        }
    }

    /// <summary>NINA calls the others that wait for the image only after this, and not at all if it throws.</summary>
    private void OnSaved(object sender, ImageSavedEventArgs e)
    {
        try
        {
            lock (gate)
            {
                if (disposed || e == null) return;
                // Images are saved side by side; under the lock number and events have the same order
                SavedImage image = SavedImage.From(e, topic.Count + 1, time.GetUtcNow().UtcDateTime);
                topic = topic with { Count = topic.Count + 1, Last = image };
                state.Raise(Topic, "saved", image);
                var file = new SavedFile($"{state.Session}-{image.Number}", image, e.PathToImage?.LocalPath);
                saved.Add(file);
                if (e.MetaData != null && saving.Remove(e.MetaData, out var waiting)) waiting.SetResult(new SaveResult(topic.Count, image.Filename));
                BitmapSource shown = e.Image;
                _ = Task.Run(() => WhenSaved?.Invoke(file, shown));
            }
        }
        catch (Exception ex)
        {
            logWarning($"v3: a saved image could not be reported: {ex}");
        }
    }

    /// <summary>NINA knows only the numbers of Windows.</summary>
    private static bool IsFullOnLinux(Exception exception)
    {
        const int noSpaceLeft = 28;
        while (exception is not (null or IOException)) exception = exception.InnerException;
        return !OperatingSystem.IsWindows() && exception?.HResult == noSpaceLeft;
    }

    private Task OnSaveFailed(object sender, ImageSaveFailedEventArgs e)
    {
        lock (gate)
        {
            if (e?.MetaData != null && saving.Remove(e.MetaData, out var waiting))
            {
                waiting.SetException(new JobFailedException(
                    $"{Topic}.{(e.IsDiskFull || IsFullOnLinux(e.Exception) ? "diskFull" : "saveFailed")}", e.Exception?.Message ?? "NINA could not save the image"));
            }
        }
        return Task.CompletedTask;
    }

    private void OnPrepared(object sender, ImagePreparedEventArgs e)
    {
        try
        {
            if (e?.RenderedImage?.RawImageData is not { } data) return;
            lock (gate)
            {
                if (disposed) return;
                Picture picture = Pictures.AddPrepared(data);
                topic = topic with { Prepared = new PreparedPicture(picture.Id, picture.Date) };
            }
        }
        catch (Exception ex)
        {
            logWarning($"v3: a prepared image could not be reported: {ex}");
        }
    }
}
