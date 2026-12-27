using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;

namespace TouchNStars.Server.V3.Domains;

/// <summary>The file has no pixels that can be read without decoding all of it.</summary>
internal sealed class NoThumbnailException(string message) : Exception(message);

/// <summary>
/// A small, stretched picture of a FITS or XISF file. Reads only some rows of it: loading the whole image as NINA does
/// takes seconds and hundreds of megabytes on a Raspberry Pi, for each file of a list.
/// </summary>
internal static class FileThumbnail
{
    private const int Quality = 75;
    private const int RowsPerPixel = 4;

    /// <summary>Of the background in the picture, from 0 to 1.</summary>
    private const double Background = 0.2;

    /// <summary>Where the pixels are. The planes of a color picture follow each other.</summary>
    internal sealed record Raster(long Start, int Width, int Height, int Planes, int Bytes, bool IsFloat, bool IsSigned, bool IsBigEndian);

    public static byte[] Render(string path, int maxDimension)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Raster raster;
        try
        {
            raster = ReadRaster(file);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or XmlException or EndOfStreamException)
        {
            throw new NoThumbnailException(ex.Message);
        }
        if (raster.Width < 1 || raster.Height < 1 || raster.Start + (long)raster.Width * raster.Height * raster.Planes * raster.Bytes > file.Length)
        {
            throw new NoThumbnailException("The image is incomplete");
        }

        int step = Math.Max(1, (int)Math.Ceiling(Math.Max(raster.Width, raster.Height) / (double)maxDimension));
        int width = Math.Max(1, raster.Width / step), height = Math.Max(1, raster.Height / step);
        byte[][] planes = Enumerable.Range(0, raster.Planes).Select(plane => Stretch(Sample(file, raster, plane, step, width, height))).ToArray();
        byte[] pixels = new byte[width * height * planes.Length];
        // Blue comes first
        for (int plane = 0; plane < planes.Length; plane++)
        {
            for (int i = 0; i < planes[plane].Length; i++) pixels[i * planes.Length + planes.Length - 1 - plane] = planes[plane][i];
        }
        PixelFormat format = planes.Length == 3 ? PixelFormats.Bgr24 : PixelFormats.Gray8;
        return PictureRenderer.Encode(BitmapSource.Create(width, height, 96, 96, format, null, pixels, width * planes.Length), null, Quality);
    }

    private static Raster ReadRaster(FileStream file)
    {
        Span<byte> start = stackalloc byte[16];
        file.ReadExactly(start);
        if (start[..8].SequenceEqual("XISF0100"u8)) return ReadXisf(file, BinaryPrimitives.ReadInt32LittleEndian(start[8..]));
        if (start[..6].SequenceEqual("SIMPLE"u8)) return ReadFits(file);
        throw new NoThumbnailException("Neither FITS nor XISF");
    }

    private static Raster ReadFits(FileStream file)
    {
        const int blockSize = 2880, cardSize = 80, maximumBlocks = 200;
        var values = new Dictionary<string, string>();
        var block = new byte[blockSize];
        file.Position = 0;
        for (int number = 1; number <= maximumBlocks; number++)
        {
            file.ReadExactly(block);
            for (int i = 0; i < blockSize; i += cardSize)
            {
                string card = Encoding.ASCII.GetString(block, i, cardSize);
                string name = card[..8].TrimEnd();
                if (name == "END") return ToRaster(values, (long)number * blockSize);
                if (card[8] == '=') values.TryAdd(name, card[9..].Split('/')[0].Trim());
            }
        }
        throw new NoThumbnailException("The header has no end");
    }

    private static Raster ToRaster(Dictionary<string, string> values, long start)
    {
        int Number(string name) => values.TryGetValue(name, out string value)
            ? int.Parse(value, CultureInfo.InvariantCulture)
            : throw new NoThumbnailException($"{name} is missing");
        int axes = Number("NAXIS");
        if (axes is not (2 or 3)) throw new NoThumbnailException("No image");
        int bits = Number("BITPIX");
        if (bits is not (8 or 16 or 32 or -32 or -64)) throw new NoThumbnailException("Unknown pixels");
        return new Raster(start, Number("NAXIS1"), Number("NAXIS2"), axes == 3 && Number("NAXIS3") == 3 ? 3 : 1, Math.Abs(bits) / 8,
            IsFloat: bits < 0, IsSigned: bits > 8, IsBigEndian: true);
    }

    private static Raster ReadXisf(FileStream file, int length)
    {
        const int maximumHeader = 16 * 1024 * 1024;
        if (length is < 1 or > maximumHeader) throw new NoThumbnailException("The header is too large");
        var header = new byte[length];
        file.ReadExactly(header);
        using var reader = XmlReader.Create(new MemoryStream(header), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        XElement image = XDocument.Load(reader).Descendants().FirstOrDefault(element => element.Name.LocalName == "Image")
            ?? throw new NoThumbnailException("No image");
        string Value(string name) => (string)image.Attribute(name) ?? "";
        string[] location = Value("location").Split(':');
        if (Value("compression") != "" || location is not ["attachment", _, _] || Value("pixelStorage") is not ("" or "Planar" or "planar"))
        {
            throw new NoThumbnailException("The pixels are compressed or elsewhere");
        }
        int[] geometry = Value("geometry").Split(':').Select(part => int.Parse(part, CultureInfo.InvariantCulture)).ToArray();
        if (geometry.Length != 3) throw new NoThumbnailException("No flat image");
        (int bytes, bool isFloat) = Value("sampleFormat") switch
        {
            "UInt8" => (1, false),
            "UInt16" => (2, false),
            "UInt32" => (4, false),
            "Float32" => (4, true),
            "Float64" => (8, true),
            _ => throw new NoThumbnailException("Unknown pixels")
        };
        return new Raster(long.Parse(location[1], CultureInfo.InvariantCulture), geometry[0], geometry[1], geometry[2] >= 3 ? 3 : 1, bytes, isFloat,
            IsSigned: false, IsBigEndian: Value("byteOrder") == "big");
    }

    /// <summary>The mean of some rows and all columns that become one pixel.</summary>
    private static double[] Sample(FileStream file, Raster raster, int plane, int step, int width, int height)
    {
        int rowSize = raster.Width * raster.Bytes;
        // An even number, so that the colors of a Bayer pattern are always mixed alike
        int rows = Math.Min(step, RowsPerPixel);
        var row = new byte[rowSize];
        var sums = new double[width * height];
        for (int y = 0; y < height; y++)
        {
            file.Position = raster.Start + ((long)plane * raster.Height + (long)y * step) * rowSize;
            for (int i = 0; i < rows; i++)
            {
                file.ReadExactly(row);
                for (int x = 0; x < width * step; x++) sums[y * width + x / step] += Read(row.AsSpan(x * raster.Bytes, raster.Bytes), raster);
            }
        }
        for (int i = 0; i < sums.Length; i++) sums[i] /= rows * step;
        return sums;
    }

    private static double Read(ReadOnlySpan<byte> pixel, Raster raster)
    {
        ulong bits = 0;
        if (raster.IsBigEndian) foreach (byte part in pixel) bits = bits << 8 | part;
        else for (int i = pixel.Length - 1; i >= 0; i--) bits = bits << 8 | pixel[i];
        double value = (raster.IsFloat, raster.Bytes, raster.IsSigned) switch
        {
            (true, 4, _) => BitConverter.UInt32BitsToSingle((uint)bits),
            (true, _, _) => BitConverter.UInt64BitsToDouble(bits),
            (_, 2, true) => (short)bits,
            (_, 4, true) => (int)bits,
            _ => bits
        };
        return double.IsFinite(value) ? value : 0;
    }

    /// <summary>Like the automatic stretch of NINA: what is far below the background is black, the background a dark gray.</summary>
    private static byte[] Stretch(double[] values)
    {
        double[] sorted = values.Order().ToArray();
        double median = sorted[sorted.Length / 2];
        double spread = 1.4826 * values.Select(value => Math.Abs(value - median)).Order().ElementAt(values.Length / 2);
        double black = Math.Max(sorted[0], median - 2.8 * spread), range = sorted[^1] - black;
        if (range <= 0) return new byte[values.Length];
        double background = (median - black) / range;
        // The midtones that bring the background to where it should be
        double midtones = background is > 0 and < Background ? background * (Background - 1) / (2 * background * Background - Background - background) : 0.5;
        return Array.ConvertAll(values, value =>
        {
            double part = Math.Clamp((value - black) / range, 0, 1);
            return (byte)Math.Round(255 * (midtones - 1) * part / ((2 * midtones - 1) * part - midtones));
        });
    }
}
