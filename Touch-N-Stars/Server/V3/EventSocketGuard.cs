using System.Threading.Tasks;
using EmbedIO;

namespace TouchNStars.Server.V3;

/// <summary>
/// Answers what EmbedIO's WebSocket module would answer without an error body: other addresses below its own (even
/// with 200) and a wanted subprotocol. Has to come right before the socket with the same address.
/// </summary>
internal sealed class EventSocketGuard : WebModuleBase
{
    public EventSocketGuard(string baseRoute) : base(baseRoute)
    {
        this.HandleHttpException(V3Http.HandleHttpException);
    }

    /// <summary>What it does not reject goes on to the next module.</summary>
    public override bool IsFinalHandler => false;

    protected override Task OnRequestAsync(IHttpContext context)
    {
        if (context.RequestedPath != "/") throw HttpException.NotFound();
        CheckHandshake(context);
        return Task.CompletedTask;
    }

    public static void CheckHandshake(IHttpContext context)
    {
        // CustomHeaderModule has already answered a CORS preflight.
        if (context.Request.HttpVerb is not (HttpVerbs.Get or HttpVerbs.Options)) throw V3Http.MethodNotAllowed(context, [HttpVerbs.Get]);
        if (context.Request.Headers[HttpHeaderNames.SecWebSocketProtocol] != null)
        {
            throw HttpException.BadRequest("Sec-WebSocket-Protocol is not supported.");
        }
    }
}
