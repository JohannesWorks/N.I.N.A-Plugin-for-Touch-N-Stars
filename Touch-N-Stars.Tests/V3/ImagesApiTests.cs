using System.Net;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;
using NINA.Image.Interfaces;
using NINA.PlateSolving;
using NINA.WPF.Base.Interfaces.Mediator;
using SixLabors.ImageSharp.PixelFormats;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>Images over HTTP: size, caching, statistics, solving, renaming and deleting.</summary>
[Collection(HostCollection.Name)]
public sealed class ImagesApiTests : CameraApiTest
{
    private const string FileName = "2026-12-25_22-25-14_Ha_300.00s_0002.fits";
    private readonly string folder = Directory.CreateTempSubdirectory("tns-images-").FullName;
    private string FilePath => Path.Combine(folder, FileName);

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        Directory.Delete(folder, true);
    }

    /// <summary>One NINA has saved, with its file. Returns the id.</summary>
    private async Task<string> Saved(string name = FileName, BitmapSource? shown = null)
    {
        string path = Path.Combine(folder, name);
        File.WriteAllText(path, "raw");
        int before = (int)(await Topic())["count"]!;
        Rig.Images.Save(new ImageSavedEventArgs { MetaData = FakePicture.Create().MetaData, PathToImage = new Uri(path), Image = shown, Duration = 300, Filter = "Ha" });
        await RigApi.Until(async () => (int)(await Topic())["count"]! == before + 1);
        return $"{Api.Session}-{before + 1}";
    }

    private async Task<JsonNode> Topic()
    {
        JsonNode? topic = null;
        await RigApi.Until(async () => (topic = (await Api.State())["topics"]!["images"]) != null);
        return topic!;
    }

    private async Task<string> Prepared(IImageData? data = null)
    {
        string? before = (string?)(await Topic())["prepared"]?["id"];
        Rig.Imaging.Prepare(data ?? FakePicture.Create());
        string? id = null;
        await RigApi.Until(async () => (id = (string?)(await Topic())["prepared"]?["id"]) != before);
        return id!;
    }

    private Task<HttpResponseMessage> Get(string path, string? etag = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"api/v3/images/{path}");
        if (etag != null) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        return Api.Http.SendAsync(request);
    }

    private static async Task<(int Width, int Height)> Size(HttpResponseMessage response)
    {
        Assert.Equal((HttpStatusCode.OK, "image/jpeg"), (response.StatusCode, response.Content.Headers.ContentType?.MediaType));
        var info = await SixLabors.ImageSharp.Image.IdentifyAsync(await response.Content.ReadAsStreamAsync());
        return (info.Width, info.Height);
    }

    [Fact]
    public async Task The_picture_NINA_shows_is_in_the_topic()
    {
        await Prepared();
        JsonNode topic = await Topic();
        topic["prepared"]!["date"] = "2026-12-25T21:30:15.5Z";
        ContractFixtures.AssertMatches("topics/images.prepared.json", topic.ToJsonString().Replace(Api.Session, "b1f0c2d4e6a8"));
        // The same one again, with another stretch
        IImageData data = FakePicture.Create();
        string second = await Prepared(data);
        Rig.Imaging.Prepare(data);
        await Task.Delay(700);
        Assert.Equal(second, (string?)(await Topic())["prepared"]!["id"]);
    }

    [RenderingTheory]
    [InlineData("", 64, 32)]
    [InlineData("?maxDimension=16", 16, 8)]
    [InlineData("?maxDimension=20000&quality=1", 64, 32)]
    public async Task A_picture_has_the_size_that_was_asked_for(string query, int width, int height)
    {
        Assert.Equal((width, height), await Size(await Get(await Prepared() + query)));
        Assert.Equal((width, height), await Size(await Get(await Saved() + query)));
    }

    [Theory]
    [InlineData("?maxDimension=0")]
    [InlineData("?maxDimension=20001")]
    [InlineData("?maxDimension=1.5")]
    [InlineData("?quality=0")]
    [InlineData("?quality=101")]
    [InlineData("?quality=x")]
    public async Task A_size_that_is_never_possible_is_refused(string query) =>
        RigApi.AssertError(await Api.Send("GET", $"images/{await Prepared()}{query}"), 400, "request.invalid");

    [RenderingTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_bayered_picture_is_in_color_as_NINA_is_set(bool debayer)
    {
        // In this order: NINA turns debayering on with it
        Rig.ImageSettings.UnlinkedStretch = true;
        Rig.ImageSettings.DebayerImage = debayer;
        Rig.CameraSettings.BayerPattern = NINA.Core.Enum.BayerPatternEnum.RGGB;
        using HttpResponseMessage response = await Get(await Prepared(FakePicture.Create(isBayered: true)));
        using var image = SixLabors.ImageSharp.Image.Load<Rgb24>(await response.Content.ReadAsByteArrayAsync());
        var pixels = new Rgb24[image.Width * image.Height];
        image.CopyPixelDataTo(pixels);
        Assert.Equal(debayer, pixels.Any(pixel => Math.Abs(pixel.R - pixel.G) > 5));
    }

    [RenderingFact]
    public async Task A_client_that_has_the_picture_does_not_get_it_again()
    {
        string id = await Prepared();
        using HttpResponseMessage first = await Get(id);
        string etag = first.Headers.ETag!.Tag;
        Assert.Equal("no-cache, private", first.Headers.CacheControl!.ToString());
        using HttpResponseMessage second = await Get(id, etag);
        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
        Assert.Empty(await second.Content.ReadAsByteArrayAsync());
        Assert.Equal(etag, second.Headers.ETag!.Tag);
        // Another size or another stretch is another picture
        Assert.Equal(HttpStatusCode.OK, (await Get($"{id}?maxDimension=16", etag)).StatusCode);
        Rig.ImageSettings.AutoStretchFactor = 0.5;
        Assert.Equal(HttpStatusCode.OK, (await Get(id, etag)).StatusCode);
    }

    [RenderingFact]
    public async Task Many_who_ask_at_once_make_it_read_once()
    {
        string id = await Saved();
        Rig.Files.Load = _ =>
        {
            Thread.Sleep(300);
            return FakePicture.Create();
        };
        await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ => Assert.Equal((64, 32), await Size(await Get(id)))));
        await Get(id);
        Assert.Single(Rig.Files.Read);
        // Meanwhile the server answers others
        Rig.Files.Load = _ =>
        {
            Thread.Sleep(2000);
            return FakePicture.Create();
        };
        Task<HttpResponseMessage> slow = Get($"{id}?maxDimension=20");
        Assert.NotNull(await Api.State());
        Assert.False(slow.IsCompleted);
        await slow;
    }

    /// <summary>A picture whose rendering lasts until the test ends it, so that all others have to wait.</summary>
    private async Task<(Task<HttpResponseMessage> Request, ManualResetEventSlim End)> BlockRendering()
    {
        var end = new ManualResetEventSlim();
        var began = new TaskCompletionSource();
        IImageData data = FakePicture.Create();
        string id = await Prepared(InterfaceFake.Create<IImageData>((method, args) =>
        {
            if (method.Name == "RenderImage")
            {
                began.TrySetResult();
                end.Wait(TimeSpan.FromSeconds(15));
            }
            return method.Invoke(data, args);
        }));
        Task<HttpResponseMessage> request = Get(id);
        await began.Task;
        return (request, end);
    }

    [RenderingFact]
    public async Task Deleting_and_renaming_do_not_wait_for_the_pictures_of_others()
    {
        string deleted = await Saved(), renamed = await Saved("second.fits");
        (Task<HttpResponseMessage> request, ManualResetEventSlim end) = await BlockRendering();
        Task<HttpResponseMessage> waiting = Get(deleted), other = Get(renamed);
        await Task.Delay(200);
        Assert.Equal(200, (await Api.Send("DELETE", $"images/{deleted}")).Status);
        Assert.Equal(200, (await Api.Post($"images/{renamed}/prefix", Body("""{"prefix":"BAD_"}"""))).Status);
        Assert.False(request.IsCompleted || waiting.IsCompleted);
        end.Set();
        Assert.Equal(HttpStatusCode.NotFound, (await waiting).StatusCode);
        Assert.Equal((64, 32), await Size(await other));
        Assert.Equal([Path.Combine(folder, "BAD_second.fits")], Rig.Files.Read);
        await request;
    }

    [RenderingFact]
    public async Task A_picture_that_waits_for_its_turn_is_not_kept_for_it()
    {
        string id = await Prepared();
        (Task<HttpResponseMessage> request, ManualResetEventSlim end) = await BlockRendering();
        Task<HttpResponseMessage> waiting = Get(id);
        await Task.Delay(200);
        for (int i = 0; i < PictureStore.Maximum; i++) Rig.Imaging.Prepare(FakePicture.Create());
        end.Set();
        using HttpResponseMessage response = await waiting;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("images.notFound", await response.Content.ReadAsStringAsync());
        await request;
    }

    [RenderingFact]
    public async Task Few_thumbnails_wait_with_the_picture_in_the_memory()
    {
        BitmapSource shown = FakePicture.Create(1024, 512).RenderImage().Image;
        shown.Freeze();
        (Task<HttpResponseMessage> request, ManualResetEventSlim end) = await BlockRendering();
        var ids = new List<string>();
        for (int i = 0; i < 5; i++) ids.Add(await Saved($"{i}.fits", shown));
        await Task.Delay(300);
        end.Set();
        foreach (string id in ids) await Size(await Get($"{id}/thumbnail"));
        Assert.Equal(2, Rig.Files.Read.Count);
        await request;
    }

    [RenderingFact]
    public async Task A_thumbnail_is_made_of_what_NINA_shows()
    {
        BitmapSource shown = FakePicture.Create(1024, 512).RenderImage().Image;
        shown.Freeze();
        string id = await Saved(shown: shown);
        using HttpResponseMessage response = await Get($"{id}/thumbnail");
        Assert.Equal((256, 128), await Size(response));
        Assert.Contains("immutable", response.Headers.GetValues("Cache-Control").Single());
        Assert.Empty(Rig.Files.Read);
        Assert.Equal(HttpStatusCode.NotModified, (await Get($"{id}/thumbnail", response.Headers.ETag!.Tag)).StatusCode);
        // Without it, of the file
        Assert.Equal((64, 32), await Size(await Get($"{await Saved("second.fits")}/thumbnail")));
        Assert.Single(Rig.Files.Read);
    }

    [Fact]
    public async Task The_list_has_what_the_events_had()
    {
        await SendFixture("images.empty");
        await Saved("first.fits");
        await Saved();
        JsonNode list = (await Api.Send("GET", "images")).Body;
        Assert.Equal([1, 2], list["images"]!.AsArray().Select(image => (int)image!["number"]!));
        Assert.True(JsonNode.DeepEquals((await Topic())["last"], list["images"]![1]));
    }

    [Theory]
    [InlineData("GET", "")]
    [InlineData("GET", "/thumbnail")]
    [InlineData("GET", "/statistics")]
    [InlineData("POST", "/solve")]
    [InlineData("POST", "/prefix")]
    [InlineData("DELETE", "")]
    public async Task An_unknown_image(string method, string path)
    {
        var answer = await Api.Send(method, $"images/b1f0c2d4e6a8-7{path}", Body("""{"prefix":"BAD_"}"""));
        RigApi.AssertError(answer, 404, "images.notFound");
        if (path is "" or "/thumbnail") ContractFixtures.AssertMatches("errors/images.notFound.json", answer.Body.ToJsonString());
    }

    [Fact]
    public async Task A_file_that_is_gone()
    {
        string id = await Saved();
        File.Delete(FilePath);
        RigApi.AssertError(await Api.Send("GET", $"images/{id}"), 404, "images.notFound", "This image is gone");
        RigApi.AssertError(await Api.Send("GET", $"images/{id}/thumbnail"), 404, "images.notFound");
        RigApi.AssertError(await Api.Post($"images/{id}/prefix", Body("""{"prefix":"BAD_"}""")), 404, "images.notFound");
        // The user wants it off the list
        Assert.Equal(200, (await Api.Send("DELETE", $"images/{id}")).Status);
        Assert.Empty((await Api.Send("GET", "images")).Body["images"]!.AsArray());
    }

    [Fact]
    public async Task Statistics_of_a_picture()
    {
        string id = await Prepared();
        var answer = await Api.Send("GET", $"images/{id}/statistics");
        Assert.Equal(200, answer.Status);
        // The fixture has only the beginning of the histogram
        JsonArray histogram = answer.Body["Histogram"]!.AsArray();
        Assert.True(histogram.Count > 100);
        while (histogram.Count > 3) histogram.RemoveAt(3);
        JsonNode expected = ContractFixtures.Read("commands/images.statistics.json")["answer"]!;
        Assert.True(JsonNode.DeepEquals(expected, answer.Body), answer.Body.ToJsonString());
    }

    [Fact]
    public async Task A_picture_is_solved()
    {
        await Prepared();
        await SendFixture("images.solve");
        await Api.Ended($"{Api.Session}-1");
        await AssertJobs("jobs.images.solve");
        Rig.Solver.Solve = (_, _, _) => Task.FromResult(new PlateSolveResult { Success = false });
        AssertFixture("images.solveFailed", await Api.RunJob($"images/{Api.Session}-p1/solve"));
    }

    [Fact]
    public async Task Solving_is_canceled()
    {
        string id = await Prepared();
        Rig.Solver.Solve = async (_, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return null!;
        };
        string job = await Api.StartJob($"images/{id}/solve");
        RigApi.AssertError(await Api.Post($"images/{id}/solve"), 409, "images.busy", "images.solve is running");
        await Api.Send("DELETE", $"jobs/{job}");
        Assert.Equal("canceled", (string?)(await Api.Ended(job))["state"]);
    }

    [RenderingFact]
    public async Task An_image_is_renamed_and_deleted()
    {
        await Saved();
        await SendFixture("images.prefix");
        Assert.False(File.Exists(FilePath));
        Assert.True(File.Exists(Path.Combine(folder, $"BAD_{FileName}")));
        await RigApi.Until(async () => (int?)(await Topic())["revision"] == 1);
        Assert.Equal($"BAD_{FileName}", (string?)(await Topic())["last"]!["Filename"]);
        Assert.Equal((64, 32), await Size(await Get($"{Api.Session}-1")));

        File.WriteAllText(Path.Combine(folder, $"BAD_BAD_{FileName}"), "another");
        AssertFixture("images.fileExists", 409, await Api.Post($"images/{Api.Session}-1/prefix", Body("""{"prefix":"BAD_"}""")));

        await SendFixture("images.delete");
        Assert.False(File.Exists(Path.Combine(folder, $"BAD_{FileName}")));
        RigApi.AssertError(await Api.Send("DELETE", $"images/{Api.Session}-1"), 404, "images.notFound");
        await RigApi.Until(async () => (int?)(await Topic())["revision"] == 2);
        // Still the last one that was saved, and the numbers go on
        Assert.Equal(1, (int)(await Topic())["last"]!["number"]!);
        Assert.Equal($"{Api.Session}-2", await Saved("next.fits"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../")]
    [InlineData("a\\")]
    [InlineData("C:")]
    [InlineData("a\n")]
    public async Task A_prefix_stays_a_part_of_the_name(string prefix)
    {
        string id = await Saved();
        RigApi.AssertError(await Api.Post($"images/{id}/prefix", new JsonObject { ["prefix"] = prefix }), 400, "request.invalid");
        Assert.True(File.Exists(FilePath));
    }

    /// <summary>Another program has it open.</summary>
    [Fact]
    public async Task A_file_that_cannot_be_deleted_stays_on_the_list()
    {
        string id = await Saved();
        await using FileStream open = File.OpenRead(FilePath);
        RigApi.AssertError(await Api.Send("DELETE", $"images/{id}"), 500, "images.failed");
        Assert.Single((await Api.Send("GET", "images")).Body["images"]!.AsArray());
    }

    [Fact]
    public async Task A_new_session_knows_nothing_of_the_old_one()
    {
        string picture = await Prepared(), saved = await Saved();
        await Api.DisposeAsync();
        await using RigApi second = await RigApi.StartAsync(Rig);
        foreach (string id in new[] { picture, saved }) RigApi.AssertError(await second.Send("GET", $"images/{id}"), 404, "images.notFound");
        Assert.Equal((1, 1), (Rig.Images.Subscribers, Rig.Imaging.Subscribers));
    }
}

public sealed class RenderCacheTests
{
    [Fact]
    public async Task What_has_waited_too_long_is_not_rendered_any_more()
    {
        using var one = new SemaphoreSlim(0, 1);
        var cache = new RenderCache(one, 100, patience: TimeSpan.FromMilliseconds(50));
        int renders = 0;
        Task<byte[]> Render()
        {
            renders++;
            return Task.FromResult(new byte[1]);
        }
        await Assert.ThrowsAsync<RenderBusyException>(() => cache.GetAsync("a", Render).WaitAsync(TimeSpan.FromSeconds(5)));
        one.Release();
        Assert.Equal(0, renders);
        // Whoever asks again gets it, and once more without rendering
        await cache.GetAsync("a", Render);
        await cache.GetAsync("a", Render);
        Assert.Equal((1, 1), (renders, one.CurrentCount));
    }

    [Fact]
    public async Task A_failure_is_not_kept_and_the_oldest_goes_first()
    {
        var cache = new RenderCache(new SemaphoreSlim(1, 1), 2);
        var rendered = new List<string>();
        Task<byte[]> Get(string key) => cache.GetAsync(key, () =>
        {
            rendered.Add(key);
            return Task.FromResult(new byte[1]);
        });
        await Assert.ThrowsAsync<IOException>(() => cache.GetAsync("a", () => throw new IOException()));
        foreach (string key in new[] { "a", "b", "a", "c", "a", "b" }) await Get(key);
        Assert.Equal(["a", "b", "c", "b"], rendered);
    }
}

public sealed class PictureStoreTests
{
    private readonly ManualTimeProvider time = new();

    /// <summary>In pictures.</summary>
    private PictureStore Store(int size) => new("s", time, size * 2L * FakePicture.Width * FakePicture.Height);

    private static string Known(PictureStore store) =>
        string.Join(" ", Enumerable.Range(1, 20).Where(number => store.Find($"s-p{number}") != null));

    [Theory]
    [InlineData(100, "2 8 9 10")] // the last one a client has taken, the present one, and those before
    [InlineData(3, "2 9 10")]
    [InlineData(1, "2 10")]
    public void The_last_capture_stays_and_others_as_long_as_there_is_room(int size, string expected)
    {
        PictureStore store = Store(size);
        store.AddCaptured("camera", FakePicture.Create());
        store.AddCaptured("camera", FakePicture.Create());
        for (int i = 0; i < 8; i++) store.AddPrepared(FakePicture.Create());
        Assert.Equal(expected, Known(store));
    }

    [Fact]
    public void A_capture_makes_room_after_an_hour()
    {
        PictureStore store = Store(1);
        store.AddCaptured("camera", FakePicture.Create());
        store.AddCaptured("guidecamera", FakePicture.Create());
        time.Advance(PictureStore.CaptureStays - TimeSpan.FromSeconds(1));
        store.AddPrepared(FakePicture.Create());
        Assert.Equal("1 2 3", Known(store));
        time.Advance(TimeSpan.FromSeconds(1));
        store.AddPrepared(FakePicture.Create());
        Assert.Equal("4", Known(store));
    }

    [Fact]
    public void A_capture_that_NINA_prepares_is_the_same_picture()
    {
        PictureStore store = Store(3);
        IImageData data = FakePicture.Create();
        Assert.Same(store.AddCaptured("camera", data), store.AddPrepared(data));
    }
}
