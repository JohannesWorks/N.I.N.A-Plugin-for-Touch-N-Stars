using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.WebSockets;
using NINA.Core.Utility;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3;

/// <summary>Answers and errors of <c>/api/v3</c>: real status codes with <c>{ code, message }</c>.</summary>
internal static class V3Http
{
    /// <summary>A command names things and sets values; images and files do not come this way.</summary>
    public const int MaximumBody = 64 * 1024;
    public const int MaximumText = 200;

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static Task SendJson(IHttpContext context, string json)
    {
        context.Response.Headers.Set(HttpHeaderNames.CacheControl, "no-store");
        return context.SendStringAsync(json, MimeType.Json, Utf8NoBom);
    }

    /// <summary>For a picture that looks different with other settings of NINA: the browser keeps it, but asks each time.</summary>
    public const string AskAgain = "private, no-cache";

    /// <summary>For an address whose content is always the same.</summary>
    public const string NeverChanges = "private, max-age=31536000, immutable";

    /// <summary>Whether the client has the picture already. Then this is the answer.</summary>
    public static bool HasAlready(IHttpContext context, string etag, string cacheControl)
    {
        if (context.Request.Headers.GetValues(HttpHeaderNames.IfNoneMatch)?.Any(known => known.Contains(etag)) != true) return false;
        SetCaching(context, etag, cacheControl);
        context.Response.StatusCode = 304;
        return true;
    }

    /// <param name="image">Null if there is no such picture.</param>
    /// <param name="area">Of the error codes.</param>
    public static async Task SendPicture(IHttpContext context, ImageContent image, string cacheControl, string area)
    {
        if (image == null)
        {
            await SendResult(context, CommandResult.Failed(404, $"{area}.notFound", "There is no such image"));
            return;
        }
        if (HasAlready(context, image.ETag, cacheControl)) return;
        byte[] content;
        try
        {
            content = await image.RenderAsync();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            await SendResult(context, CommandResult.Failed(404, $"{area}.notFound", "This image is gone"));
            return;
        }
        catch (RenderBusyException ex)
        {
            await SendResult(context, Jobs.Busy(area, ex.Message));
            return;
        }
        await SendJpeg(context, content, image.ETag, cacheControl);
    }

    public static async Task SendJpeg(IHttpContext context, byte[] image, string etag, string cacheControl)
    {
        SetCaching(context, etag, cacheControl);
        context.Response.ContentType = "image/jpeg";
        context.Response.ContentLength64 = image.Length;
        await context.Response.OutputStream.WriteAsync(image);
    }

    private static void SetCaching(IHttpContext context, string etag, string cacheControl)
    {
        context.Response.Headers.Set(HttpHeaderNames.CacheControl, cacheControl);
        context.Response.Headers.Set(HttpHeaderNames.ETag, etag);
    }

    /// <summary>A number of the address, null if it is not there.</summary>
    public static int? Number(string value, string field, int minimum, int maximum)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (int.TryParse(value, out int number) && number >= minimum && number <= maximum) return number;
        throw HttpException.BadRequest($"{field} has to be a whole number from {minimum} to {maximum}");
    }

    /// <summary>The JSON body of a command.</summary>
    public static async Task<T> ReadBody<T>(IHttpContext context, int maximum = MaximumBody) where T : class
    {
        await using Stream body = context.OpenRequestStream();
        // Also for a client that does not say how much it sends
        long expected = context.Request.ContentLength64 is > 0 and var known ? Math.Min(known, maximum) : maximum;
        var buffer = new byte[expected + 1];
        int length = await body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
        if (length > expected)
        {
            // Unread data would make the system cut the connection before the answer arrives
            await body.CopyToAsync(Stream.Null);
            throw HttpException.BadRequest($"The body is larger than {maximum} bytes");
        }
        try
        {
            return ContractJson.Deserialize<T>(buffer.AsSpan(0, length)) ?? throw new JsonException("The body is null");
        }
        catch (JsonException ex)
        {
            throw HttpException.BadRequest($"Invalid body: {ex.Message}");
        }
    }

    public static void Require(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) throw HttpException.BadRequest($"The body needs a {field}");
        if (value.Length > MaximumText) throw HttpException.BadRequest($"{field} is longer than {MaximumText} characters");
    }

    public static void Require(bool? value, string field)
    {
        if (value == null) throw HttpException.BadRequest($"The body needs {field}, true or false");
    }

    /// <summary>NaN is out of every range.</summary>
    public static void Require(double? value, string field, double minimum, double maximum)
    {
        if (value == null) throw HttpException.BadRequest($"The body needs a {field}");
        if (!(value >= minimum && value <= maximum)) throw HttpException.BadRequest($"{field} has to be from {minimum} to {maximum}");
    }

    /// <summary>The number after which a list of the past is to begin, from <c>?after=</c>; without it the whole list.</summary>
    public static long After(IHttpContext context)
    {
        string text = context.GetRequestQueryData()["after"];
        if (text == null) return 0;
        return long.TryParse(text, out long after) && after >= 0 ? after : throw HttpException.BadRequest("after has to be a whole number from 0");
    }

    public static Task SendResult(IHttpContext context, CommandResult result)
    {
        context.Response.StatusCode = result.Status;
        return SendJson(context, ContractJson.Serialize(result.Body));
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

        // No error: on PINS every ERROR in the log can sound the alarm
        Logger.Warning($"v3: {context.Request.HttpMethod} {context.Request.Url.AbsolutePath} failed: {exception}");
        return SendError(context, 500, "server.unexpected", exception.Message);
    }

    public static Task SendError(IHttpContext context, int status, string code, string message)
    {
        // EmbedIO does not count a request that ended with an exception as handled and would hand it on, after this
        // answer, to the next module: the old "/api" or the event socket.
        context.SetHandled();
        context.Response.StatusCode = status;
        return SendJson(context, ContractJson.Serialize(new ErrorInfo(code, message)));
    }
}
