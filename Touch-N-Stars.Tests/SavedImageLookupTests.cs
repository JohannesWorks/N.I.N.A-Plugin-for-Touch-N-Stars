using TouchNStars.Server.Services;
using Xunit;

namespace TouchNStars.Tests;

public class SavedImageLookupTests
{
    [Fact]
    public void FindsAFileNameAsTheFileSystemDoes()
    {
        string root = Directory.CreateTempSubdirectory("tns-saved-image-").FullName;
        try
        {
            string night = Directory.CreateDirectory(Path.Combine(root, "2026-01-01")).FullName;
            string path = Path.Combine(night, "M42_Ha_0001.fits");
            File.WriteAllText(path, "");

            Assert.Equal(path, RawImageService.FindOnDisk(root, "M42_Ha_0001.fits"));
            Assert.Equal(OperatingSystem.IsWindows() ? path : null, RawImageService.FindOnDisk(root, "m42_HA_0001.FITS"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
