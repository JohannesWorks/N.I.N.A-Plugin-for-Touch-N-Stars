using NINA.Core.Enum;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using TouchNStars.Server.Services;
using Xunit;

namespace TouchNStars.Tests;

public class BayerOffsetTests
{
    private static IImageData Frame(SensorType pattern, int offsetX, int offsetY)
    {
        var metaData = new ImageMetaData();
        metaData.Camera.SensorType = pattern;
        metaData.Camera.BayerOffsetX = offsetX;
        metaData.Camera.BayerOffsetY = offsetY;
        return InterfaceFake.Create<IImageData>((method, _) => method.Name == "get_MetaData" ? metaData : null);
    }

    [Theory]
    [InlineData(0, 0, SensorType.RGGB)]
    [InlineData(1, 0, SensorType.GRBG)]
    [InlineData(0, 1, SensorType.GBRG)]
    [InlineData(1, 1, SensorType.BGGR)]
    public void OffsetsShiftThePattern(int offsetX, int offsetY, SensorType expected)
    {
        var auto = new ImagePreviewService.CaptureBayerSource(BayerPatternEnum.Auto, false, SensorType.Monochrome, 0, 0);
        Assert.Equal(expected, ImagePreviewService.ResolveBayerPattern(Frame(SensorType.RGGB, offsetX, offsetY)));
        Assert.Equal(expected, ImagePreviewService.ResolveCapturePattern(Frame(SensorType.RGGB, offsetX, offsetY), auto));

        // The frame names no pattern: the connected camera's pattern and offsets apply
        var camera = new ImagePreviewService.CaptureBayerSource(BayerPatternEnum.Auto, true, SensorType.RGGB, offsetX, offsetY);
        Assert.Equal(expected, ImagePreviewService.ResolveCapturePattern(Frame(SensorType.Monochrome, 0, 0), camera));
    }
}
