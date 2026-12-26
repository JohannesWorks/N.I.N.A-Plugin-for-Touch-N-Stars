using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.WebApi;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3;

/// <summary>The body of a command that needs nothing else.</summary>
internal record CommandRequest
{
    [JsonPropertyName("requestId")] public string RequestId { get; init; }

    /// <summary>Throws a <see cref="HttpException"/> if a value is missing or never possible.</summary>
    public virtual void Check() => V3Http.Require(RequestId, "requestId");
}

/// <summary>For whatever is on or off.</summary>
internal sealed record EnabledRequest : CommandRequest
{
    [JsonPropertyName("enabled")] public bool? Enabled { get; init; }

    public override void Check()
    {
        base.Check();
        V3Http.Require(Enabled, "enabled");
    }
}

/// <summary>Reads the body, carries a command out once per request id and answers.</summary>
public abstract class CommandController : WebApiController
{
    private readonly RequestLog requests;

    private protected CommandController(RequestLog requests)
    {
        this.requests = requests;
    }

    /// <param name="maximumBody">In bytes, for a command that brings a whole file along.</param>
    private protected async Task Run<TRequest>(Func<TRequest, Task<CommandResult>> execute, int maximumBody = V3Http.MaximumBody) where TRequest : CommandRequest
    {
        TRequest request = await V3Http.ReadBody<TRequest>(HttpContext, maximumBody);
        request.Check();
        string body = ContractJson.Serialize(request);
        // The log keeps it for a long time
        if (body.Length > V3Http.MaximumBody) body = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        string command = $"{HttpContext.Request.HttpMethod} {HttpContext.RequestedPath} {body}";
        await V3Http.SendResult(HttpContext, await requests.RunOnce(request.RequestId, command, () => execute(request)));
    }

    private protected Task Run<TRequest>(Func<TRequest, CommandResult> execute) where TRequest : CommandRequest =>
        Run<TRequest>(request => Task.FromResult(execute(request)));

    private protected Task Run(Func<CommandResult> execute) => Run<CommandRequest>(_ => execute());

    private protected Task Run(Func<Task<CommandResult>> execute) => Run<CommandRequest>(_ => execute());
}
