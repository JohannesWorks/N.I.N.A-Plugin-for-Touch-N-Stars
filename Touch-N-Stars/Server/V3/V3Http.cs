using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.WebSockets;
using NINA.Core.Utility;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3;

/// <summary>Answers and errors of <c>/api/v3</c>: real status codes with <c>{ code, message }</c>.</summary>
internal static class V3Http
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static Task SendJson(IHttpContext context, string json)
    {
        context.Response.Headers.Set(HttpHeaderNames.CacheControl, "no-store");
        return context.SendStringAsync(json, MimeType.Json, Utf8NoBom);
    }

    /// <summary>To be thrown for a known address with a method it does not have.</summary>
    public static HttpException MethodNotAllowed(IHttpContext context, IEnumerable<HttpVerbs> allowed)
    {
        context.Response.Headers.Set(HttpHeaderNames.Allow,
            string.Join(", ", allowed.Distinct().Select(verb => verb.ToString().ToUpperInvariant())));
        return HttpException.MethodNotAllowed();
    }

    /// <summary>What EmbedIO rejects itself, e.g. an unknown address.</summary>
    public static Task HandleHttpException(IHttpContext context, IHttpException exception)
    {
        // CustomHeaderModule has already answered a CORS preflight; no route handles its verb.
        if (context.Request.HttpVerb == HttpVerbs.Options) return Task.CompletedTask;

        string address = $"{context.Request.HttpMethod} {context.Request.Url.AbsolutePath}";
        return exception.StatusCode switch
        {
            404 => SendError(context, 404, "request.unknownAddress", $"Unknown address: {address}"),
            405 => SendError(context, 405, "request.methodNotAllowed", $"Method not allowed: {address}"),
            >= 400 and < 500 => SendError(context, 400, "request.invalid", exception.Message ?? $"Invalid request: {address}"),
            _ => SendError(context, 500, "server.unexpected", exception.Message ?? "Unexpected error")
        };
    }

    public static Task HandleException(IHttpContext context, Exception exception)
    {
        // A request to /ws/events that is no WebSocket handshake
        if (exception is WebSocketException) return SendError(context, 400, "request.invalid", exception.Message);

        Logger.Error($"v3: {context.Request.HttpMethod} {context.Request.Url.AbsolutePath} failed: {exception}");
        return SendError(context, 500, "server.unexpected", exception.Message);
    }

    private static Task SendError(IHttpContext context, int status, string code, string message)
    {
        // EmbedIO does not count a request that ended with an exception as handled and would hand it on, after this
        // answer, to the next module: the old "/api" or the event socket.
        context.SetHandled();
        context.Response.StatusCode = status;
        return SendJson(context, ContractJson.Serialize(new ErrorInfo(code, message)));
    }
}
