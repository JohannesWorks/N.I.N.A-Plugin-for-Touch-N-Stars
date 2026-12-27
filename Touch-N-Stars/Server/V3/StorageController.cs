using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3;

internal record DriveRequest : CommandRequest
{
    [JsonPropertyName("drive")] public string Drive { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Drive, "drive");
    }
}

internal sealed record CopyRequest : DriveRequest
{
    [JsonPropertyName("paths")] public IReadOnlyList<string> Paths { get; init; }
    [JsonPropertyName("fill")] public bool Fill { get; init; }
    [JsonPropertyName("eject")] public bool Eject { get; init; }

    public override void Check()
    {
        base.Check();
        if (Paths != null) ChosenPaths.Check(Paths);
    }
}

/// <summary>Copies images to a USB drive at the computer.</summary>
public sealed class StorageController : CommandController
{
    private readonly StorageCommands storage;

    internal StorageController(StorageCommands storage, RequestLog requests) : base(requests)
    {
        this.storage = storage;
    }

    [Route(HttpVerbs.Get, "/storage/drives/{id}/pending")]
    public async Task Pending(string id) => await V3Http.SendResult(HttpContext, await storage.PendingAsync(id, HttpContext.CancellationToken));

    [Route(HttpVerbs.Post, "/storage/copy")]
    public Task Copy() => Run<CopyRequest>(request => Task.FromResult(storage.Copy(request.Drive, request.Paths, request.Fill, request.Eject)), ChosenPaths.MaximumBody);

    [Route(HttpVerbs.Post, "/storage/eject")]
    public Task Eject() => Run<DriveRequest>(request => storage.Eject(request.Drive));
}
