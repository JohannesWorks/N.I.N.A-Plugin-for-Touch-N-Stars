using System;
using System.Collections.Generic;
using System.Linq;
using NINA.Image.Interfaces;

namespace TouchNStars.Server.V3.Domains;

/// <summary>A picture in memory, as the camera delivered it.</summary>
/// <param name="Camera">The topic of the camera if a client has taken it, null if NINA only prepared it.</param>
/// <param name="TakenAt">A timestamp, which does not jump when the clock is set.</param>
internal sealed record Picture(string Id, DateTime Date, IImageData Data, string Camera, long TakenAt);

/// <summary>
/// Pictures that can be fetched without having been saved: the one NINA has prepared last, which NINA keeps itself, and the
/// last one a client has taken with each camera. Others only as long as there is plenty of memory.
/// </summary>
internal sealed class PictureStore(string session, TimeProvider time = null, long? maximumBytes = null)
{
    /// <summary>For an app that was closed during the exposure. Afterwards the next picture takes its place.</summary>
    public static readonly TimeSpan CaptureStays = TimeSpan.FromHours(1);

    /// <summary>A client may still be fetching the picture before.</summary>
    public const int Maximum = 4;

    /// <summary>128 MB on a Raspberry Pi with 2 GB: enough for one picture of 61 megapixels.</summary>
    private readonly long maximumBytes = maximumBytes ?? Math.Min(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 16, 512L * 1024 * 1024);

    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly object gate = new();

    /// <summary>The newest last.</summary>
    private readonly List<Picture> pictures = new();
    private Picture prepared;
    private int lastNumber;

    public Picture AddCaptured(string camera, IImageData data) => Add(data, camera);

    /// <summary>One that a client has just taken keeps its id.</summary>
    public Picture AddPrepared(IImageData data)
    {
        lock (gate)
        {
            // The one before may go now
            prepared = null;
            return prepared = Known(data) ?? Add(data, null);
        }
    }

    public Picture Find(string id)
    {
        lock (gate) return pictures.Find(picture => picture.Id == id);
    }

    private Picture Known(IImageData data) => pictures.Find(picture => ReferenceEquals(picture.Data.Data, data.Data));

    private Picture Add(IImageData data, string camera)
    {
        lock (gate)
        {
            // With the session in front an id of before a restart never means a picture of today
            var picture = new Picture($"{session}-p{++lastNumber}", time.GetUtcNow().UtcDateTime, data, camera, time.GetTimestamp());
            pictures.Add(picture);
            RemoveOld(picture);
            return picture;
        }
    }

    private void RemoveOld(Picture newest)
    {
        Picture[] kept = pictures.Where(picture => picture == newest || picture == prepared || IsLastCapture(picture)).ToArray();
        long bytes = kept.Sum(Size);
        int count = kept.Length;
        foreach (Picture picture in pictures.Except(kept).Reverse().ToArray())
        {
            bytes += Size(picture);
            if (++count > Maximum || bytes > maximumBytes) pictures.Remove(picture);
        }
    }

    private bool IsLastCapture(Picture picture) => picture.Camera != null
        && picture == pictures.FindLast(other => other.Camera == picture.Camera)
        && time.GetElapsedTime(picture.TakenAt) < CaptureStays;

    private static long Size(Picture picture) => 2L * picture.Data.Properties.Width * picture.Data.Properties.Height;
}
