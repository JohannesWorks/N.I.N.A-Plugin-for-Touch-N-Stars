using System.Collections.Generic;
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

/// <summary>The files and folders a command is about.</summary>
internal static class ChosenPaths
{
    private const int Maximum = 5000;

    /// <summary>As many long paths</summary>
    public const int MaximumBody = 2 * 1024 * 1024;

    public static void Check(IReadOnlyList<string> paths)
    {
        if (paths.Count is 0 or > Maximum) throw HttpException.BadRequest($"paths has to have 1 to {Maximum} entries");
        if (!paths.All(IsAbsolute)) throw HttpException.BadRequest("paths have to be absolute");
    }

    public static bool IsAbsolute(string path) => !string.IsNullOrWhiteSpace(path) && !path.Contains('\0') && Path.IsPathFullyQualified(path);
}

internal sealed record TransferRequest : CommandRequest
{
    [JsonPropertyName("paths")] public IReadOnlyList<string> Paths { get; init; }
    [JsonPropertyName("target")] public string Target { get; init; }

    public override void Check()
    {
        base.Check();
        ChosenPaths.Check(Paths ?? []);
        if (!ChosenPaths.IsAbsolute(Target)) throw HttpException.BadRequest("target has to be absolute");
    }
}

/// <summary>Files and folders of the computer.</summary>
public sealed class FilesController : CommandController
{
    private const int DefaultDimension = 160;

    private readonly FileCommands files;

    internal FilesController(FileCommands files, RequestLog requests) : base(requests)
    {
        this.files = files;
    }

    [Route(HttpVerbs.Post, "/files/copy")]
    public Task Copy() => Transfer(move: false);

    [Route(HttpVerbs.Post, "/files/move")]
    public Task Move() => Transfer(move: true);

    private Task Transfer(bool move) =>
        Run<TransferRequest>(request => Task.FromResult(files.Transfer(request.Paths, request.Target, move)), ChosenPaths.MaximumBody);

    [Route(HttpVerbs.Get, "/files/thumbnail")]
    public async Task Thumbnail([QueryField] string path, [QueryField] string maxDimension, [QueryField] string version)
    {
        if (!ChosenPaths.IsAbsolute(path)) throw HttpException.BadRequest("path has to be absolute");
        int size = V3Http.Number(maxDimension, "maxDimension", 16, 512) ?? DefaultDimension;
        try
        {
            string caching = string.IsNullOrEmpty(version) ? V3Http.AskAgain : V3Http.NeverChanges;
            await V3Http.SendPicture(HttpContext, files.FindThumbnail(path, size), caching, "files");
        }
        catch (NoThumbnailException ex)
        {
            await V3Http.SendResult(HttpContext, CommandResult.Failed(415, "files.noThumbnail", ex.Message));
        }
    }
}
