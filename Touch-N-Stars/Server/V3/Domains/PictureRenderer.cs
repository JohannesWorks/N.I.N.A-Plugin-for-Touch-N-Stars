using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NINA.Core.Enum;
using NINA.Image.Interfaces;
using NINA.Profile.Interfaces;
using TouchNStars.Server.Services;

namespace TouchNStars.Server.V3.Domains;

/// <summary>Makes a JPEG of a raw picture, stretched and debayered as NINA is set to show it.</summary>
internal sealed class PictureRenderer(Mediators nina)
{
    /// <summary>The settings of NINA that change how a picture looks.</summary>
    internal sealed record Look(
        double StretchFactor, double BlackClipping, bool Unlinked, bool Debayer, ImagePreviewService.CaptureBayerSource Bayer);

    public Look ReadLook()
    {
        IImageSettings settings = nina.Profile.ActiveProfile.ImageSettings;
        return new Look(settings.AutoStretchFactor, settings.BlackClipping, settings.UnlinkedStretch, settings.DebayerImage,
            ImagePreviewService.CaptureBayerSource.Read(nina));
    }

    /// <summary>A picture from the camera, in color if NINA shows it in color.</summary>
    public Task<byte[]> RenderAsync(IImageData data, Look look, int? maxDimension, int quality)
    {
        SensorType pattern = data.Properties.IsBayered && look.Debayer
            ? ImagePreviewService.ResolveCapturePattern(data, look.Bayer)
            : SensorType.Monochrome;
        return RenderAsync(data, pattern, look, maxDimension, quality);
    }

    /// <summary>Reads a saved image. Until then nobody can rename or delete the file.</summary>
    public async Task<IImageData> ReadFileAsync(string path)
    {
        // The format has no meaning any more, but this is the overload every version has
#pragma warning disable CS0618
        IImageData data = await nina.ImageDataFactory.CreateFromFile(path, 16, false, RawConverterEnum.FREEIMAGE).ConfigureAwait(false);
#pragma warning restore CS0618
        return ImagePreviewService.ApplyBayerDetection(data);
    }

    /// <summary>One read from a file, always in color if the file names a pattern.</summary>
    public Task<byte[]> RenderSavedAsync(IImageData data, Look look, int? maxDimension, int quality)
    {
        SensorType pattern = data.Properties.IsBayered ? ImagePreviewService.ResolveBayerPattern(data) : SensorType.Monochrome;
        return RenderAsync(data, pattern, look, maxDimension, quality);
    }

    private static async Task<byte[]> RenderAsync(IImageData data, SensorType pattern, Look look, int? maxDimension, int quality)
    {
        IRenderedImage image = data.RenderImage();
        bool isColor = ImagePreviewService.IsDebayerablePattern(pattern);
        // Without the single colors NINA quietly stretches all of them alike
        if (isColor) image = image.Debayer(bayerPattern: pattern, saveColorChannels: look.Unlinked);
        image = await image.Stretch(look.StretchFactor, look.BlackClipping, isColor && look.Unlinked).ConfigureAwait(false);
        return Encode(image.Image, maxDimension, quality);
    }

    /// <summary>Never enlarges.</summary>
    /// <param name="maxDimension">Of the longer side in pixels, null for the full size.</param>
    public static byte[] Encode(BitmapSource image, int? maxDimension, int quality)
    {
        double scale = (double)(maxDimension ?? int.MaxValue) / Math.Max(image.PixelWidth, image.PixelHeight);
        if (scale < 1) image = new TransformedBitmap(image, new ScaleTransform(scale, scale));
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
