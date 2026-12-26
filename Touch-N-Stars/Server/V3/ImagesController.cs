using System;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using EmbedIO.WebApi;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3;

internal sealed record PrefixRequest : CommandRequest
{
    /// <summary>What Windows does not allow in a name, everywhere: the images may be copied there.</summary>
    private const string Forbidden = "\\/:*?\"<>|";

    [JsonPropertyName("prefix")] public string Prefix { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Prefix, "prefix");
        if (Prefix.Any(character => char.IsControl(character) || Forbidden.Contains(character)))
        {
            throw HttpException.BadRequest("prefix has characters a file name cannot have");
        }
    }
}

/// <summary>The images of this session. The pictures themselves are the only answers of v3 that are no JSON.</summary>
public sealed class ImagesController : CommandController
{
    private const int DefaultQuality = 90;
    private const int LargestDimension = 20000;

    private readonly ImageCommands images;

    internal ImagesController(ImageCommands images, RequestLog requests) : base(requests)
    {
        this.images = images;
    }

    [Route(HttpVerbs.Get, "/images")]
    public Task List() => V3Http.SendResult(HttpContext, new CommandResult(200, images.List()));

    [Route(HttpVerbs.Get, "/images/{id}")]
    public Task Read(string id, [QueryField] string maxDimension, [QueryField] string quality) => Send(images.Find(id,
        V3Http.Number(maxDimension, "maxDimension", 16, LargestDimension),
        V3Http.Number(quality, "quality", 1, 100) ?? DefaultQuality), V3Http.AskAgain);

    [Route(HttpVerbs.Get, "/images/{id}/thumbnail")]
    public Task ReadThumbnail(string id) => Send(images.FindThumbnail(id), V3Http.NeverChanges);

    [Route(HttpVerbs.Get, "/images/{id}/statistics")]
    public async Task ReadStatistics(string id) => await V3Http.SendResult(HttpContext, await images.StatisticsAsync(id));

    [Route(HttpVerbs.Post, "/images/{id}/solve")]
    public Task Solve(string id) => Run(() => images.Solve(id));

    [Route(HttpVerbs.Post, "/images/{id}/prefix")]
    public Task AddPrefix(string id) => Run<PrefixRequest>(request => images.RenameAsync(id, request.Prefix));

    /// <summary>Without a body, like every DELETE: a repetition finds nothing any more.</summary>
    [Route(HttpVerbs.Delete, "/images/{id}")]
    public async Task Delete(string id) => await V3Http.SendResult(HttpContext, await images.DeleteAsync(id));

    private async Task Send(ImageContent image, string cacheControl)
    {
        if (image == null)
        {
            await V3Http.SendResult(HttpContext, ImageCommands.NotFound());
            return;
        }
        if (V3Http.HasAlready(HttpContext, image.ETag, cacheControl)) return;
        byte[] content;
        try
        {
            content = await image.RenderAsync();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            await V3Http.SendResult(HttpContext, ImageCommands.NotFound("This image is gone"));
            return;
        }
        catch (RenderBusyException ex)
        {
            await V3Http.SendResult(HttpContext, Jobs.Busy("images", ex.Message));
            return;
        }
        await V3Http.SendJpeg(HttpContext, content, image.ETag, cacheControl);
    }
}
