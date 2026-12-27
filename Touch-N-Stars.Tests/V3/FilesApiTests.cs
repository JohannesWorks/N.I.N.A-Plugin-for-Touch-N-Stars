using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>Copying and moving between folders, and the small pictures of the list.</summary>
[Collection(HostCollection.Name)]
public sealed class FilesApiTests : IAsyncLifetime
{
    private readonly string root = Directory.CreateTempSubdirectory("tns-files-").FullName;
    private RigApi api = null!;
    private string Target => Path.Combine(root, "archive");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Target);
        api = await RigApi.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await api.DisposeAsync();
        Directory.Delete(root, true);
    }

    private string Write(string name, string content = "raw")
    {
        string path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string[] All() => Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();

    private JsonObject Body(string target, params string[] names) => new()
    {
        ["target"] = Path.Combine(root, target),
        ["paths"] = new JsonArray(names.Select(name => (JsonNode)Path.Combine(root, name)).ToArray())
    };

    private static string Result(int done, int failed = 0) => $$"""{"done":{{done}},"failed":{{failed}}}""";

    /// <summary>As if the target were on another drive.</summary>
    private void OtherDrive() => api.Files.MoveEntry = (_, _) => throw new IOException("other drive", OperatingSystem.IsWindows() ? unchecked((int)0x80070011) : 18);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FilesAndFoldersAreMoved(bool toOtherDrive)
    {
        Write("night/M31/a.fits", "a");
        Write("night/M31/deep/b.fits", "b");
        Write("flat.fits", "f");
        if (toOtherDrive) OtherDrive();
        RigApi.AssertSucceeded(await api.RunJob("files/move", Body("archive", "night/M31", "flat.fits")), Result(2));
        Assert.Equal(["archive/M31/a.fits", "archive/M31/deep/b.fits", "archive/flat.fits"], All());
        Assert.False(Directory.Exists(Path.Combine(root, "night/M31")));
        Assert.True(Directory.Exists(Path.Combine(root, "night")));
    }

    [Fact]
    public async Task CopyingKeepsTheOriginals()
    {
        string source = Write("night/a.fits", "12345");
        File.SetLastWriteTimeUtc(source, new DateTime(2026, 12, 25, 21, 30, 0, DateTimeKind.Utc));
        Directory.CreateDirectory(Path.Combine(root, "night/empty"));
        RigApi.AssertSucceeded(await api.RunJob("files/copy", Body("archive", "night")), Result(1));
        Assert.Equal(["archive/night/a.fits", "night/a.fits"], All());
        Assert.True(Directory.Exists(Path.Combine(Target, "night/empty")));
        Assert.Equal(File.GetLastWriteTimeUtc(source), File.GetLastWriteTimeUtc(Path.Combine(Target, "night/a.fits")));
    }

    [Theory]
    [InlineData("files/copy", false)]
    [InlineData("files/move", false)]
    [InlineData("files/move", true)]
    public async Task NothingIsOverwritten(string command, bool toOtherDrive)
    {
        Write("a.fits", "new");
        Write("night/x.fits", "new");
        Write("archive/a.fits", "old");
        Write("archive/night/x.fits", "old");
        if (toOtherDrive) OtherDrive();
        RigApi.AssertSucceeded(await api.RunJob(command, Body("archive", "a.fits", "night")), Result(2));
        Assert.Equal("old", File.ReadAllText(Path.Combine(Target, "a.fits")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(Target, "a (2).fits")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(Target, "night/x.fits")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(Target, "night (2)/x.fits")));
    }

    [Fact]
    public async Task InTheSameFolderAMoveDoesNothingAndACopyMakesASecondOne()
    {
        Write("a.fits");
        RigApi.AssertSucceeded(await api.RunJob("files/move", Body("", "a.fits")), Result(1));
        Assert.Equal(["a.fits"], All());
        RigApi.AssertSucceeded(await api.RunJob("files/copy", Body("", "a.fits")), Result(1));
        Assert.Equal(["a (2).fits", "a.fits"], All());
    }

    [Fact]
    public async Task WhatWasNotCopiedStays()
    {
        Write("a.fits");
        RigApi.AssertSucceeded(await api.RunJob("files/move", Body("archive", "a.fits", "gone.fits")), Result(1, 1));
        if (OperatingSystem.IsWindows()) return;
        Write("night/b.fits");
        File.CreateSymbolicLink(Path.Combine(root, "night/link"), Target);
        OtherDrive();
        RigApi.AssertSucceeded(await api.RunJob("files/move", Body("archive", "night")), Result(0, 1));
        Assert.True(File.Exists(Path.Combine(root, "night/b.fits")));
        Assert.True(File.Exists(Path.Combine(Target, "night/b.fits")));
    }

    [Fact]
    public async Task ALinkIsNotMovedWithWhatItPointsTo()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("real/a.fits");
        File.CreateSymbolicLink(Path.Combine(root, "link"), Path.Combine(root, "real"));
        OtherDrive();
        RigApi.AssertSucceeded(await api.RunJob("files/move", Body("archive", "link")), Result(0, 1));
        Assert.True(File.Exists(Path.Combine(root, "real/a.fits")));
    }

    [Fact]
    public async Task AFileWrittenAgainAfterItWasCopiedStays()
    {
        string path = Write("a.fits", "old");
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 12, 25, 21, 30, 0, DateTimeKind.Utc));
        // Asked once the content was copied
        bool Rewrite()
        {
            File.WriteAllText(path, "new");
            return false;
        }
        var transfer = new FileTransfer([path], Target, true, Rewrite, new JobContext(CancellationToken.None, _ => { }), (_, _) => throw new IOException("other drive", OperatingSystem.IsWindows() ? unchecked((int)0x80070011) : 18));
        Assert.Equal(new TransferResult(0, 1), await transfer.RunAsync());
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Equal("old", File.ReadAllText(Path.Combine(Target, "a.fits")));
    }

    [Fact]
    public async Task ANameTheTargetCannotHaveDoesNotStopTheOthers()
    {
        if (OperatingSystem.IsWindows()) return;
        // With the suffix of an unfinished file it is longer than 255 characters
        string longName = $"night/{new string('x', 245)}.fits";
        Write(longName);
        Write("night/z.fits");
        OtherDrive();
        RigApi.AssertSucceeded(await api.RunJob("files/move", Body("archive", "night")), Result(0, 1));
        Assert.True(File.Exists(Path.Combine(root, longName)));
        Assert.True(File.Exists(Path.Combine(Target, "night/z.fits")));
    }

    [Fact]
    public async Task WhatCannotWorkIsRefused()
    {
        Write("night/M31/a.fits");
        RigApi.AssertError(await api.Post("files/move", Body("night/M31", "night")), 409, "files.intoItself");
        RigApi.AssertError(await api.Post("files/copy", Body("night", "night")), 409, "files.intoItself");
        RigApi.AssertError(await api.Post("files/copy", Body("gone", "night")), 404, "files.notFound");
        RigApi.AssertError(await api.Post("files/copy", Body("night")), 400, "request.invalid");
        RigApi.AssertError(await api.Post("files/copy"), 400, "request.invalid");
        JsonObject relative = Body("night", "archive");
        relative["target"] = "night";
        RigApi.AssertError(await api.Post("files/move", relative), 400, "request.invalid");
        Assert.Equal(["night/M31/a.fits"], All());
    }

    [Theory]
    [InlineData("copy")]
    [InlineData("move")]
    public void TheExamplesOfTheContractAreUnderstood(string name)
    {
        JsonObject body = ContractFixtures.Read($"commands/files.{name}.json")["body"]!.AsObject();
        Assert.Equal(["requestId", "paths", "target"], body.Select(field => field.Key));
    }

    [Fact]
    public void ProgressLooksAsInTheContract() => Assert.True(JsonNode.DeepEquals(
        ContractFixtures.Read("topics/jobs.files.move.json")[0]!["progress"],
        JsonNode.Parse(ContractJson.Serialize(new TransferProgress(12, 140, 600000000, 7000000000, "M31_Ha_300s_0012.fits")))));

    // --- Thumbnails

    private const int Width = 400, Height = 200;

    /// <summary>Dark, with a bright right half.</summary>
    private static ushort Pixel(int x, int y) => (ushort)((x >= Width / 2 ? 40000 : 1000) + (x * 7 + y * 13) % 50);

    private string WriteFits(string name)
    {
        string header = string.Concat(new[] { "SIMPLE  =                    T", "BITPIX  =                   16", "NAXIS   =                    2",
            $"NAXIS1  = {Width,20} / width", $"NAXIS2  = {Height,20}", "BZERO   =                32768", "END" }.Select(card => card.PadRight(80))).PadRight(2880);
        var pixels = new byte[Width * Height * 2];
        for (int i = 0; i < Width * Height; i++) BinaryPrimitives.WriteInt16BigEndian(pixels.AsSpan(i * 2), (short)(Pixel(i % Width, i / Width) - 32768));
        string path = Path.Combine(root, name);
        File.WriteAllBytes(path, [.. Encoding.ASCII.GetBytes(header), .. pixels]);
        return path;
    }

    private string WriteXisf(string name, string more = "")
    {
        byte[] xml = Encoding.UTF8.GetBytes($"""<?xml version="1.0"?><xisf version="1.0" xmlns="http://www.pixinsight.com/xisf"><Image geometry="{Width}:{Height}:1" sampleFormat="UInt16" {more} location="attachment:4096:{Width * Height * 2}"/></xisf>""");
        var content = new byte[4096 + Width * Height * 2];
        "XISF0100"u8.CopyTo(content);
        BinaryPrimitives.WriteInt32LittleEndian(content.AsSpan(8), xml.Length);
        xml.CopyTo(content, 16);
        for (int i = 0; i < Width * Height; i++) BinaryPrimitives.WriteUInt16LittleEndian(content.AsSpan(4096 + i * 2), Pixel(i % Width, i / Width));
        string path = Path.Combine(root, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private Task<HttpResponseMessage> Thumbnail(string path, string more = "") => api.Http.GetAsync($"api/v3/files/thumbnail?path={Uri.EscapeDataString(path)}{more}");

    [RenderingFact]
    public Task AFitsFileHasAThumbnail() => HasThumbnail(WriteFits("Müller #1 & 2.fits"));

    [RenderingFact]
    public Task AnXisfFileHasAThumbnail() => HasThumbnail(WriteXisf("a.xisf"));

    private async Task HasThumbnail(string path)
    {
        using HttpResponseMessage answer = await Thumbnail(path, "&maxDimension=100&version=1");
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal("image/jpeg", answer.Content.Headers.ContentType!.MediaType);
        Assert.Contains("immutable", answer.Headers.CacheControl!.ToString());
        byte[] jpeg = await answer.Content.ReadAsByteArrayAsync();
        Assert.Equal([0xFF, 0xD8], jpeg[..2]);
        (int width, int height) = Size(jpeg);
        Assert.Equal((100, 50), (width, height));
    }

    /// <summary>From the start of the frame.</summary>
    private static (int, int) Size(byte[] jpeg)
    {
        int at = 2;
        while (jpeg[at + 1] is not (0xC0 or 0xC2)) at += 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at + 2));
        return (BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at + 7)), BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at + 5)));
    }

    [Fact]
    public async Task WhatHasNoThumbnailSaysSo()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await Thumbnail(Path.Combine(root, "gone.fits"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Thumbnail("a.fits")).StatusCode);
        string cut = WriteFits("cut.fits");
        File.WriteAllBytes(cut, File.ReadAllBytes(cut)[..20000]);
        foreach (string path in new[] { Write("a.txt", "some text that is no image"), Write("short.fits", "SIMPLE"), cut, WriteXisf("packed.xisf", "compression=\"lz4:1\"") })
        {
            using HttpResponseMessage answer = await Thumbnail(path);
            Assert.Equal(415, (int)answer.StatusCode);
            Assert.Equal("files.noThumbnail", (string?)JsonNode.Parse(await answer.Content.ReadAsStringAsync())!["code"]);
        }
    }
}
