using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Threading.Tasks;
using EmbedIO;
using NINA.Core.Utility;

namespace TouchNStars.Server.V3.NinaApi;

/// <summary>
/// <c>/api/nina/…</c> is <c>/v2/api/…</c> of the ninaAPI. Its answers go to the client as they are, errors included, and
/// without a time limit, because a capture or a connect takes minutes. A client that goes away does not end the request:
/// the ninaAPI would carry it out anyway, and a stop sent by an app that closes must not get lost.
/// </summary>
internal sealed class NinaApiForwarder(string baseRoute, NinaApiLink link) : WebModuleBase(baseRoute)
{
    private const string Target = "/v2/api";

    /// <summary>They belong to a single connection, or HttpClient and EmbedIO set them themselves.</summary>
    private static readonly HashSet<string> NotPassedOn = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "TE", "Trailer", "Transfer-Encoding", "Upgrade",
        "Host", "Expect", "Content-Length"
    };

    public override bool IsFinalHandler => true;

    protected override async Task OnRequestAsync(IHttpContext context)
    {
        // CustomHeaderModule has already answered a CORS preflight.
        if (context.Request.HttpVerb == HttpVerbs.Options) return;

        if (await link.FindPort().ConfigureAwait(false) is not { } port)
        {
            await SendError(context, 503, NinaApiLink.NotRunning, "The Advanced API is not installed or its web server is off").ConfigureAwait(false);
            return;
        }

        using HttpMessageInvoker client = NinaApiLink.ForOneRequest();
        using HttpRequestMessage request = CreateRequest(context, port);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, context.CancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.InnerException is SocketException) // while connecting; later it is an IOException
        {
            await SendError(context, 503, NinaApiLink.NotRunning, $"The Advanced API does not answer on port {port}").ConfigureAwait(false);
            return;
        }
        catch (HttpRequestException ex)
        {
            Logger.Warning($"v3: no answer of the Advanced API to {request.Method} {request.RequestUri.AbsolutePath}: {ex.Message}");
            // Not "not running": it may have carried the request out
            await SendError(context, 502, "ninaApi.noAnswer", "The Advanced API ended the connection without an answer").ConfigureAwait(false);
            return;
        }

        using (response)
        {
            await SendAnswer(context, response).ConfigureAwait(false);
        }
    }

    private static HttpRequestMessage CreateRequest(IHttpContext context, int port)
    {
        // EmbedIO has resolved ".." and "//" before it chose this module. An encoded slash stays encoded, as in the name
        // of a target, and the ninaAPI does not take it for a separator either.
        var address = new Uri($"http://127.0.0.1:{port}{Target}{context.RequestedPath}{context.Request.Url.Query}");
        if (!address.AbsolutePath.StartsWith($"{Target}/", StringComparison.Ordinal)) throw HttpException.NotFound();

        var request = new HttpRequestMessage(new HttpMethod(context.Request.HttpMethod), address);
        if (context.Request.HasEntityBody)
        {
            request.Content = new StreamContent(context.Request.InputStream);
            request.Content.Headers.ContentLength = context.Request.ContentLength64;
        }
        foreach (string name in context.Request.Headers.AllKeys)
        {
            if (NotPassedOn.Contains(name)) continue;
            string value = context.Request.Headers[name];
            if (!request.Headers.TryAddWithoutValidation(name, value)) request.Content?.Headers.TryAddWithoutValidation(name, value);
        }
        return request;
    }

    private static async Task SendAnswer(IHttpContext context, HttpResponseMessage response)
    {
        IHttpResponse answer = context.Response;
        answer.StatusCode = (int)response.StatusCode;
        answer.StatusDescription = response.ReasonPhrase;
        PassOn(response.Headers, answer);
        PassOn(response.Content.Headers, answer);
        if (response.Content.Headers.ContentLength is { } length) answer.ContentLength64 = length;

        try
        {
            await response.Content.CopyToAsync(answer.OutputStream, context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            Logger.Warning($"v3: the Advanced API ended its answer to {context.Request.Url.AbsolutePath} too early: {ex.Message}");
            // Too late for an error. Without this the connection stays open and the client waits for the rest.
            answer.Headers.Set(HttpHeaderNames.Connection, "close");
        }
    }

    private static void PassOn(HttpHeaders headers, IHttpResponse answer)
    {
        foreach (var (name, values) in headers.NonValidated)
        {
            // CustomHeaderModule has set these; browsers reject an answer that has them twice
            if (NotPassedOn.Contains(name) || name.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase)) continue;

            if (name.Equals(HttpHeaderNames.ContentType, StringComparison.OrdinalIgnoreCase))
            {
                // With an encoding EmbedIO adds a charset, even to images
                answer.ContentEncoding = null;
                answer.ContentType = values.ToString();
            }
            else
            {
                answer.Headers.Set(name, values.ToString());
            }
        }
    }

    private static async Task SendError(IHttpContext context, int status, string code, string message)
    {
        // Unread data would make the system cut the connection before the answer arrives
        if (context.Request.HasEntityBody) await context.Request.InputStream.CopyToAsync(Stream.Null).ConfigureAwait(false);
        await V3Http.SendError(context, status, code, message).ConfigureAwait(false);
    }
}
