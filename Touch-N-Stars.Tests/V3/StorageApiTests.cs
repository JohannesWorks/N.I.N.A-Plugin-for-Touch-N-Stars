using System.Text.Json.Nodes;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>Copying images to a USB drive over HTTP; the drive is a folder.</summary>
[Collection(HostCollection.Name)]
public sealed class StorageApiTests : IAsyncLifetime
{
    private const long Gigabyte = 1_000_000_000;
    private readonly string root = Directory.CreateTempSubdirectory("tns-storage-").FullName;
    private RigApi api = null!;
    private string Images => Path.Combine(root, "images");
    private string Stick => Path.Combine(root, "stick");
    private string Copied => Path.Combine(Stick, "Touch-N-Stars");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Images);
        Directory.CreateDirectory(Stick);
        api = await RigApi.StartAsync();
        api.Rig.Profiles.Active.ImageFileSettings.FilePath = Images;
    }

    public async Task DisposeAsync()
    {
        await api.DisposeAsync();
        Directory.Delete(root, true);
    }

    private UsbDrive Drive(string? path = null) => new("sda1/7", "ASTRO", path ?? Stick, "exfat")
    {
        CanWrite = true, FreeBytes = 60 * Gigabyte, TotalBytes = 64 * Gigabyte, Volume = "1234-ABCD"
    };

    private string Id(int number = 1) => $"{api.Session}-{number}";

    private async Task<JsonNode> Topic()
    {
        // Every command reads the drives afresh; otherwise it takes the topic 2 s
        await api.Send("GET", "storage/drives/any/pending");
        return (await api.State())["topics"]!["storage"]!;
    }

    private async Task<string?> DriveState() => (string?)(await Topic())["drives"]!.AsArray().SingleOrDefault()?["state"];

    private async Task Plug(UsbDrive? drive = null, string state = "ready")
    {
        api.Usb.Plug(drive ?? Drive());
        await RigApi.Until(async () => await DriveState() == state);
    }

    /// <summary>An image that was finished some time ago.</summary>
    private void Image(string name, string content = "raw", string? folder = null)
    {
        string path = Path.Combine(folder ?? Images, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 12, 25, 21, 30, 0, DateTimeKind.Utc));
    }

    private string[] OnStick() => Directory.GetFiles(Stick, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(Stick, path)).Order(StringComparer.Ordinal).ToArray();

    private JsonObject Body(bool eject = false, params string[] paths)
    {
        var body = new JsonObject { ["drive"] = Id(), ["eject"] = eject };
        if (paths.Length > 0) body["paths"] = new JsonArray(paths.Select(path => (JsonNode)path).ToArray());
        return body;
    }

    private string Result(int files, long bytes, int present = 0, int tooLarge = 0, int noRoom = 0, int failed = 0, bool ejected = false) => new JsonObject
    {
        ["drive"] = Id(),
        ["files"] = files, ["bytes"] = bytes, ["present"] = present, ["tooLarge"] = tooLarge, ["noRoom"] = noRoom, ["failed"] = failed, ["ejected"] = ejected
    }.ToJsonString();

    private void Matches(string fixture, JsonNode actual) =>
        ContractFixtures.AssertMatches(fixture, actual.ToJsonString().Replace(api.Session, "b1f0c2d4e6a8").Replace(JsonValue.Create(Stick).ToJsonString(), "\"/media/pi/ASTRO\""));

    [Fact]
    public async Task ADriveAppearsInEveryState()
    {
        Matches("topics/storage.none.json", await Topic());
        await Plug();
        Matches("topics/storage.ready.json", await Topic());
        await Plug(Drive() with { CanWrite = false }, "readOnly");
        Matches("topics/storage.readOnly.json", await Topic());
        api.Usb.Plug();
        await RigApi.Until(async () => await DriveState() == null);
    }

    [Fact]
    public async Task TheSameDriveGetsANewIdWhenItIsPluggedInAgain()
    {
        await Plug();
        api.Usb.Plug();
        await RigApi.Until(async () => await DriveState() == null);
        await Plug();
        Assert.Equal(Id(2), (string?)(await Topic())["drives"]![0]!["id"]);
        // What was meant for the one before must not reach it
        RigApi.AssertError(await api.Post("storage/copy", Body()), 404, "storage.notFound");
    }

    [Fact]
    public async Task TheDriveWithTheImagesIsNotOffered()
    {
        api.Usb.Plug(Drive(root), Drive() with { Key = "sdb1/8", Name = "OTHER" });
        await RigApi.Until(async () => (await Topic())["drives"]!.AsArray().Count > 0);
        Assert.Equal("OTHER", (string?)Assert.Single((await Topic())["drives"]!.AsArray())!["name"]);
    }

    [Fact]
    public async Task EverythingNewIsCopiedAndTheDriveEjected()
    {
        Image("2026-12-25/M31/a.fits", "12345");
        Image("2026-12-25/M31/b.fits", "123");
        Image("Flat.fits", "1");
        await Plug();

        (int status, JsonNode pending) = await api.Send("GET", $"storage/drives/{Id()}/pending");
        Assert.Equal(200, status);
        Assert.Equal("""{"files":3,"bytes":9,"present":0,"tooLarge":0,"fits":true}""", pending.ToJsonString());

        RigApi.AssertSucceeded(await api.RunJob("storage/copy", Body(eject: true)), Result(3, 9, ejected: true));
        Assert.Equal(["Touch-N-Stars/2026-12-25/M31/a.fits", "Touch-N-Stars/2026-12-25/M31/b.fits", "Touch-N-Stars/Flat.fits"], OnStick());
        Assert.Equal("12345", File.ReadAllText(Path.Combine(Copied, "2026-12-25/M31/a.fits")));
        Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(Images, "Flat.fits")), File.GetLastWriteTimeUtc(Path.Combine(Copied, "Flat.fits")));
        await RigApi.Until(async () => await DriveState() == "ejected");
        Matches("topics/storage.ejected.json", await Topic());

        RigApi.AssertError(await api.Post("storage/copy", Body()), 409, "storage.notReady");
        RigApi.AssertSucceeded(await api.RunJob("storage/eject", new JsonObject { ["drive"] = Id() }));
    }

    [Fact]
    public async Task TheNextCopyTakesOnlyWhatIsNew()
    {
        Image("a.fits", "12345");
        await Plug();
        RigApi.AssertSucceeded(await api.RunJob("storage/copy", Body()), Result(1, 5));
        Image("b.fits", "123");
        RigApi.AssertSucceeded(await api.RunJob("storage/copy", Body()), Result(1, 3, present: 1));
        RigApi.AssertSucceeded(await api.RunJob("storage/copy", Body()), Result(0, 0, present: 2));
        Assert.True(api.Usb.Flushed > 0);
    }

    [Fact]
    public async Task ReadingAheadChangesNothingInTheFiles()
    {
        // Longer than two flushes, so that it is read ahead within the file and from one file to the next
        byte[] large = new byte[150 * 1024 * 1024 + 7], small = new byte[3 * 1024 * 1024 + 1];
        new Random(1).NextBytes(large);
        new Random(2).NextBytes(small);
        foreach (string name in new[] { "a.fits", "b.fits", "c.fits" }) Image(name);
        File.WriteAllBytes(Path.Combine(Images, "a.fits"), small);
        File.WriteAllBytes(Path.Combine(Images, "b.fits"), large);
        File.WriteAllBytes(Path.Combine(Images, "c.fits"), small);
        foreach (string name in new[] { "a.fits", "b.fits", "c.fits" })
            File.SetLastWriteTimeUtc(Path.Combine(Images, name), new DateTime(2026, 12, 25, 21, 30, 0, DateTimeKind.Utc));
        await Plug();

        RigApi.AssertSucceeded(await api.RunJob("storage/copy", Body()), Result(3, large.Length + 2L * small.Length));
        Assert.True(large.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(Copied, "b.fits"))));
        foreach (string name in new[] { "a.fits", "c.fits" })
            Assert.True(small.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(Copied, name))));
    }

    [Fact]
    public async Task NothingOnTheDriveIsOverwritten()
    {
        Image("a.fits", "new one");
        Image("a.fits", "old", Copied);
        await Plug();
        RigApi.AssertSucceeded(await api.RunJob("storage/copy", Body()), Result(1, 7));
        Assert.Equal("old", File.ReadAllText(Path.Combine(Copied, "a.fits")));
        Assert.Equal("new one", File.ReadAllText(Path.Combine(Copied, "a (2).fits")));
        RigApi.AssertSucceeded(await api.RunJob("storage/copy", Body()), Result(0, 0, present: 1));
    }

    [Fact]
    public async Task ASelectionGoesWhereTheWholeCopyPutsIt()
    {
        Image("night/M31/a.fits", "1");
        Image("night/M42/b.fits", "22");
        Image("night/c.fits", "333");
        Image("log.txt", "4444", Path.Combine(root, "elsewhere"));
        await Plug();
        JsonNode job = await api.RunJob("storage/copy", Body(paths: [Path.Combine(Images, "night/M31"), Path.Combine(Images, "night/M31/a.fits"),
            Path.Combine(Images, "night/c.fits"), Path.Combine(root, "elsewhere/log.txt"), Path.Combine(root, "gone.fits")]));
        RigApi.AssertSucceeded(job, Result(3, 8, failed: 1));
        Assert.Equal(["Touch-N-Stars/log.txt", "Touch-N-Stars/night/M31/a.fits", "Touch-N-Stars/night/c.fits"], OnStick());
        RigApi.AssertSucceeded(await api.RunJob("storage/copy", Body()), Result(1, 2, present: 2));
    }

    [Fact]
    public async Task HiddenLinkedAndUnfinishedFilesAreLeftOut()
    {
        Image("a.fits", "1");
        Image(".hidden/x.fits");
        Image(".y.fits");
        File.WriteAllText(Path.Combine(Images, "being-written.fits"), "half");
        if (!OperatingSystem.IsWindows()) Directory.CreateSymbolicLink(Path.Combine(Images, "loop"), Images);
        await Plug();
        RigApi.AssertSucceeded(await api.RunJob("storage/copy", Body()), Result(1, 1));
    }

    [Fact]
    public async Task RestsOfAnInterruptedCopyDisappear()
    {
        Image("a.fits", "12345");
        Image(".a.fits.tns-part", "12", Copied);
        await Plug();
        RigApi.AssertSucceeded(await api.RunJob("storage/copy", Body()), Result(1, 5));
        Assert.Equal(["Touch-N-Stars/a.fits"], OnStick());
    }

    [Fact]
    public async Task NothingIsCopiedWithoutEnoughRoom()
    {
        Image("a.fits");
        await Plug(Drive() with { FreeBytes = 10 });
        Assert.False((bool)(await api.Send("GET", $"storage/drives/{Id()}/pending")).Body["fits"]!);
        RigApi.AssertFailed(await api.RunJob("storage/copy", Body()), "storage.notEnoughSpace");
        Assert.Empty(OnStick());
    }

    [Fact]
    public async Task IfNotEverythingFitsTheNewestCanBeCopied()
    {
        foreach (int day in new[] { 1, 2, 3 })
        {
            Image($"{day}.fits", new string('x', day));
            File.SetLastWriteTimeUtc(Path.Combine(Images, $"{day}.fits"), new DateTime(2026, 12, day, 0, 0, 0, DateTimeKind.Utc));
        }
        await Plug(Drive() with { FreeBytes = 2 * PlannedFile.Cluster });
        Assert.Equal("""{"files":3,"bytes":6,"present":0,"tooLarge":0,"fits":false,"fittingFiles":2,"fittingBytes":5}""",
            (await api.Send("GET", $"storage/drives/{Id()}/pending")).Body.ToJsonString());
        JsonObject body = Body();
        body["fill"] = true;
        RigApi.AssertSucceeded(await api.RunJob("storage/copy", body), Result(2, 5, noRoom: 1));
        Assert.Equal(["Touch-N-Stars/2.fits", "Touch-N-Stars/3.fits"], OnStick());
        // Not one of them, so nobody is told that something was copied
        Image("4.fits");
        await Plug(Drive() with { FreeBytes = 10 });
        body.Remove("requestId");
        RigApi.AssertFailed(await api.RunJob("storage/copy", body), "storage.notEnoughSpace");
    }

    [Fact]
    public async Task ADriveThatIsPulledOutEndsTheCopy()
    {
        for (int i = 0; i < 20; i++) Image($"{i:00}.fits");
        await Plug();
        api.Usb.WhenRead = () =>
        {
            if (Directory.Exists(Copied) && Directory.GetFiles(Copied).Length >= 3) api.Usb.Plug();
        };
        RigApi.AssertFailed(await api.RunJob("storage/copy", Body(eject: true)), "storage.notFound", "The drive was pulled out");
        // Nothing goes into the folder it was mounted on
        Assert.Equal(3, OnStick().Length);
    }

    [Fact]
    public async Task ACanceledCopyLeavesOnlyCompleteFiles()
    {
        for (int i = 0; i < 50; i++) Image($"{i:00}.fits", new string('x', 1000));
        await Plug();
        var reached = new TaskCompletionSource();
        var goOn = new ManualResetEventSlim();
        api.Usb.WhenRead = () =>
        {
            if (!Directory.Exists(Copied) || Directory.GetFiles(Copied).Length < 3) return;
            reached.TrySetResult();
            goOn.Wait(TimeSpan.FromSeconds(10));
        };
        string id = await api.StartJob("storage/copy", Body());
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        RigApi.AssertError(await api.Post("storage/eject", new JsonObject { ["drive"] = Id() }), 409, "storage.busy");
        await api.Send("DELETE", $"jobs/{id}");
        goOn.Set();
        Assert.Equal("canceled", (string?)(await api.Ended(id))["state"]);
        Assert.InRange(OnStick().Length, 3, 49);
        Assert.All(OnStick(), name => Assert.Equal(1000, new FileInfo(Path.Combine(Stick, name)).Length));
    }

    [Fact]
    public async Task ADriveInUseIsNotCalledEjected()
    {
        Image("a.fits", "1");
        await Plug();
        api.Usb.EjectFails = new DriveInUseException("target is busy");
        RigApi.AssertSucceeded(await api.RunJob("storage/copy", Body(eject: true)), Result(1, 1));
        RigApi.AssertFailed(await api.RunJob("storage/eject", new JsonObject { ["drive"] = Id() }), "storage.inUse", "target is busy");
        Assert.Equal("ready", await DriveState());
    }

    [Fact]
    public async Task ADriveThisComputerCannotEjectIsNamedAsSuch()
    {
        await Plug();
        api.Usb.EjectFails = new DriveNotEjectableException("Access is denied");
        RigApi.AssertFailed(await api.RunJob("storage/eject", new JsonObject { ["drive"] = Id() }), "storage.notEjectable", "Access is denied");
    }

    [Fact]
    public async Task WithoutTheLastFlushNothingIsCalledCopied()
    {
        Image("a.fits", "1");
        await Plug();
        api.Usb.FlushFails = new IOException("Input/output error");
        Assert.Equal("failed", (string?)(await api.RunJob("storage/copy", Body(eject: true)))["state"]);
        Assert.Equal("ready", await DriveState());
    }

    [Fact]
    public async Task TheDriveWithTheImagesIsNotOfferedBehindALinkEither()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.Combine(Stick, "Images"));
        File.CreateSymbolicLink(Path.Combine(root, "disk"), Stick);
        File.CreateSymbolicLink(Path.Combine(root, "link"), Path.Combine(root, "disk", "Images"));
        api.Rig.Profiles.Active.ImageFileSettings.FilePath = Path.Combine(root, "link");
        api.Usb.Plug(Drive(), Drive(Images) with { Key = "sdb1/8", Name = "OTHER" });
        await RigApi.Until(async () => (await Topic())["drives"]!.AsArray().Count > 0);
        Assert.Equal("OTHER", (string?)Assert.Single((await Topic())["drives"]!.AsArray())!["name"]);
    }

    [Fact]
    public async Task WhatCannotWorkIsRefused()
    {
        RigApi.AssertError(await api.Post("storage/copy", new JsonObject { ["drive"] = "nothing" }), 404, "storage.notFound");
        RigApi.AssertError(await api.Send("GET", "storage/drives/nothing/pending"), 404, "storage.notFound");
        RigApi.AssertError(await api.Post("storage/eject", new JsonObject { ["drive"] = "nothing" }), 404, "storage.notFound");
        RigApi.AssertError(await api.Post("storage/copy"), 400, "request.invalid");
        await Plug();
        RigApi.AssertError(await api.Post("storage/copy", Body(paths: ["relative.fits"])), 400, "request.invalid");
        api.Rig.Profiles.Active.ImageFileSettings.FilePath = Path.Combine(root, "gone");
        RigApi.AssertError(await api.Post("storage/copy", Body()), 409, "storage.noImageFolder");
        await Plug(Drive() with { CanWrite = false }, "readOnly");
        RigApi.AssertError(await api.Post("storage/copy", Body()), 409, "storage.readOnly");
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("copy")]
    [InlineData("copySelection")]
    [InlineData("eject")]
    public async Task TheExamplesOfTheContractAreUnderstood(string name)
    {
        await Plug();
        JsonNode example = JsonNode.Parse(ContractFixtures.Read($"commands/storage.{name}.json").ToJsonString().Replace("b1f0c2d4e6a8", api.Session))!;
        (int status, JsonNode answer) = await api.Send((string)example["method"]!, ((string)example["path"]!)["/api/v3/".Length..], example["body"]?.DeepClone().AsObject());
        Assert.Equal((int)example["status"]!, status);
        Assert.Equal(example["answer"]!.AsObject().Select(field => field.Key), answer.AsObject().Select(field => field.Key));
    }

    [Fact]
    public void ProgressLooksAsInTheContract() => Assert.Equal(
        ContractFixtures.Read("topics/jobs.storage.copy.json")[0]!["progress"]!.AsObject().OrderBy(field => field.Key).Select(field => field.Value!.ToJsonString()),
        JsonNode.Parse(ContractJson.Serialize(new CopyProgress("b1f0c2d4e6a8-1", "copying") { Files = 12, TotalFiles = 140, Bytes = 600000000, TotalBytes = 7000000000, Name = "M31_Ha_300s_0012.fits" }))!
            .AsObject().OrderBy(field => field.Key).Select(field => field.Value!.ToJsonString()));
}

/// <summary>What happens over time to a drive nobody mounts.</summary>
public sealed class StorageSourceTests : IDisposable
{
    private readonly ManualTimeProvider time = new();
    private readonly FakeUsbDrives usb = new();
    private readonly LiveState state;
    private readonly StorageSource source;
    private readonly UsbDrive unmounted = new("sda1/7", "ASTRO", null, "vfat");

    public StorageSourceTests()
    {
        state = new LiveState(new Dictionary<string, bool>(), time, session: "b1f0c2d4e6a8");
        source = new StorageSource(usb, () => null!, state, _ => { }, time);
        source.Start();
    }

    public void Dispose()
    {
        source.Dispose();
        state.Dispose();
    }

    private string? State() => source.Find("b1f0c2d4e6a8-1")?.Info.State;

    [Fact]
    public async Task ItIsMountedOnceAndOnlyIfNobodyElseDoes()
    {
        usb.Plug(unmounted);
        Assert.Equal("preparing", State());
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, usb.Mounted);
        usb.MountFails = new IOException("wrong fs type");
        time.Advance(TimeSpan.FromSeconds(2));
        await RigApi.Until(() => State() == "unreadable");
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal("unreadable", State());
        Assert.Equal(1, usb.Mounted);
        // Somebody else could
        usb.Plug(unmounted with { Path = "/media/pi/ASTRO", CanWrite = true });
        Assert.Equal("ready", State());
    }

    [Fact]
    public void ItIsNotMountedAgainBetweenUnmountingAndTheEndOfTheJob()
    {
        usb.Plug(unmounted with { Path = "/media/pi/ASTRO", CanWrite = true });
        Assert.Equal("ready", State());
        time.Advance(TimeSpan.FromSeconds(60));
        source.SetEjecting("b1f0c2d4e6a8-1", true);
        usb.Plug(unmounted);
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal("ready", State());
        source.MarkEjected("b1f0c2d4e6a8-1");
        source.SetEjecting("b1f0c2d4e6a8-1", false);
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal("ejected", State());
        Assert.Equal(0, usb.Mounted);
    }

    [Fact]
    public void WhatWasEjectedIsNotMountedAgain()
    {
        usb.Plug(unmounted with { Path = "/media/pi/ASTRO", CanWrite = true });
        Assert.Equal("ready", State());
        usb.Plug(unmounted);
        source.MarkEjected("b1f0c2d4e6a8-1");
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal("ejected", State());
        Assert.Equal(0, usb.Mounted);
        usb.Plug();
        Assert.Null(State());
    }
}

/// <summary>Reading the drives of Linux, from copies of its files.</summary>
public sealed class LinuxUsbDrivesTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("tns-linux-").FullName;

    public LinuxUsbDrivesTests()
    {
        Write("proc/self/mountinfo", "");
        Directory.CreateDirectory(Path.Combine(root, "sys/class/block"));
    }

    public void Dispose() => Directory.Delete(root, true);

    private void Write(string path, string content)
    {
        path = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private void Device(string name, string number, string port, string? udev = null, bool isPartition = true, long sectors = 125_000_000)
    {
        string disk = name.TrimEnd('1', '2');
        string folder = $"sys/devices/{port}/block/{disk}" + (isPartition ? $"/{name}" : "");
        Write($"{folder}/dev", number + "\n");
        Write($"{folder}/size", $"{sectors}\n");
        if (isPartition) Write($"{folder}/partition", "1\n");
        else Write($"{folder}/diskseq", "9\n");
        File.CreateSymbolicLink(Path.Combine(root, "sys/class/block", name), Path.Combine("../..", folder["sys/".Length..]));
        Directory.CreateDirectory(Path.Combine(root, "sys/dev/block"));
        File.CreateSymbolicLink(Path.Combine(root, "sys/dev/block", number), Path.Combine("../..", folder["sys/".Length..]));
        if (udev != null) Write($"run/udev/data/b{number}", udev);
    }

    private const string Usb = "platform/scb/usb1/1-1/1-1:1.0/host0/target0:0:0/0:0:0:0";

    private IReadOnlyList<UsbDrive> Read() => new LinuxUsbDrives(root).Read();

    [Fact]
    public void AStickBeforeAndAfterItWasMounted()
    {
        if (OperatingSystem.IsWindows()) return;
        Device("mmcblk0", "179:0", "platform/mmc", isPartition: false);
        Device("sda", "8:0", Usb, isPartition: false);
        Device("sda1", "8:1", Usb, "S:disk/by-label\nE:ID_FS_LABEL_ENC=M\\xc3\\xbcller\\x20Stick\nE:ID_FS_TYPE=vfat\nE:ID_FS_UUID=68FE-EA69\n");
        Assert.Equal(new UsbDrive("sda1/9", "Müller Stick", null!, "vfat") { Volume = "68FE-EA69" }, Assert.Single(Read()));

        string mounted = Path.Combine(root, "stick here");
        Directory.CreateDirectory(mounted);
        Write("proc/self/mountinfo", "26 1 179:2 / / rw,noatime shared:1 - ext4 /dev/root rw\n"
            + $"249 26 8:1 / /media/pi/M\\303\\274ller\\040Stick rw,nosuid,nodev shared:199 - vfat /dev/sda1 rw,uid=1000\n");
        UsbDrive drive = Assert.Single(Read());
        Assert.Equal("vfat", drive.FileSystem);
        Assert.EndsWith("ller Stick", drive.Path);
        Assert.Equal(uint.MaxValue, drive.LargestFile);
        // The folder does not exist on this computer
        Assert.False(drive.CanWrite);
    }

    [Fact]
    public void ABtrfsStickIsFoundThoughItsMountHasANumberOfItsOwn()
    {
        if (OperatingSystem.IsWindows()) return;
        Device("sda", "8:0", Usb, isPartition: false);
        Device("sda1", "8:1", Usb);
        Write("proc/self/mountinfo", "249 26 0:52 / /media/pi/ASTRO rw shared:199 - btrfs /dev/sda1 rw,subvol=/\n");
        Assert.Equal("/media/pi/ASTRO", Assert.Single(Read()).Path);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/boot/firmware")]
    [InlineData("/home")]
    public void TheDriveTheSystemRunsFromIsNotListed(string mount)
    {
        if (OperatingSystem.IsWindows()) return;
        Device("sda", "8:0", Usb, isPartition: false);
        Device("sda1", "8:1", Usb);
        Device("sda2", "8:2", Usb);
        Write("proc/self/mountinfo", $"26 1 8:2 / {mount} rw shared:1 - ext4 /dev/sda2 rw\n");
        Assert.Empty(Read());
    }

    [Theory]
    [InlineData("ASTRO-sda1-9", true)]
    [InlineData("ASTRO-sda1-8", false)]
    public void TheMountOfAnEarlierStickIsNotThatOfThisOne(string folder, bool isOurs)
    {
        if (OperatingSystem.IsWindows()) return;
        Device("sda", "8:0", Usb, isPartition: false);
        Device("sda1", "8:1", Usb);
        Write("proc/self/mountinfo", $"26 1 8:1 / /media/touch-n-stars/{folder} rw shared:1 - vfat /dev/sda1 rw\n");
        Assert.Equal(isOurs, Assert.Single(Read()).Path != null);
        Directory.Delete(Path.Combine(root, "sys"), true);
        Directory.CreateDirectory(Path.Combine(root, "sys/class/block"));
        Assert.Empty(Read());
    }

    [Fact]
    public void AStickWithoutPartitionsCountsAndAnEmptyCardReaderDoesNot()
    {
        if (OperatingSystem.IsWindows()) return;
        Device("sda", "8:0", Usb, isPartition: false);
        Device("sdb", "8:16", Usb.Replace("1-1", "1-2"), isPartition: false, sectors: 0);
        Assert.Equal("USB 64 GB", Assert.Single(Read()).Name);
    }
}

public sealed class CopyPlanTests
{
    [Theory]
    [InlineData("M31.fits", "M31.fits")]
    [InlineData("M31: \"core\"?.fits", "M31_ _core__.fits")]
    [InlineData("Sh2-155. ", "Sh2-155")]
    [InlineData("..", "_")]
    public void NamesFitEveryFileSystem(string name, string expected) => Assert.Equal(expected, CopyPlan.SafeName(name));

    [Theory]
    [InlineData("vfat", uint.MaxValue)]
    [InlineData("FAT32", uint.MaxValue)]
    [InlineData("exfat", long.MaxValue)]
    [InlineData("NTFS", long.MaxValue)]
    public void Fat32HoldsNoFileOf4Gigabytes(string fileSystem, long largest) => Assert.Equal(largest, new UsbDrive("k", "n", "/p", fileSystem).LargestFile);

    [Fact]
    public void ALargeFileIsLeftOutAndNamedAsSuch()
    {
        string root = Directory.CreateTempSubdirectory("tns-plan-").FullName;
        try
        {
            string images = Directory.CreateDirectory(Path.Combine(root, "images")).FullName;
            string stick = Directory.CreateDirectory(Path.Combine(root, "stick")).FullName;
            // Takes no room on the disk
            using (FileStream video = File.Create(Path.Combine(images, "moon.ser"))) video.SetLength(4L * 1024 * 1024 * 1024);
            File.WriteAllText(Path.Combine(images, "a?.fits"), "1");
            File.WriteAllText(Path.Combine(images, "a:.fits"), "2");
            CopyPlan Plan(string fileSystem) => CopyPlan.Create(images, null, new UsbDrive("k", "n", stick, fileSystem), DateTime.UtcNow.AddMinutes(1), CancellationToken.None);
            CopyPlan plan = Plan("vfat");
            Assert.Equal((2, 1), (plan.Files.Count, plan.TooLarge));
            // Two names that become the same one
            Assert.Equal(["a_.fits", "a_ (2).fits"], plan.Files.Select(file => file.Name));
            Assert.Equal((3, 0), (Plan("exfat").Files.Count, Plan("exfat").TooLarge));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
