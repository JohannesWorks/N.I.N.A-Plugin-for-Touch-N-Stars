using System.Text.Json.Serialization;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using EmbedIO.WebApi;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3;

internal sealed record AnswerRequest(
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("button")] string Button);

internal sealed record CloseRequest([property: JsonPropertyName("requestId")] string RequestId);

/// <summary>Answers and closes the dialogs of the topic <c>dialogs</c>.</summary>
public class DialogsController : WebApiController
{
    private readonly Dialogs dialogs;
    private readonly RequestLog requests;

    internal DialogsController(Dialogs dialogs, RequestLog requests)
    {
        this.dialogs = dialogs;
        this.requests = requests;
    }

    [Route(HttpVerbs.Post, "/dialogs/{id}/answer")]
    public async Task Answer(string id)
    {
        AnswerRequest request = await V3Http.ReadBody<AnswerRequest>(HttpContext);
        V3Http.Require(request.RequestId, "requestId");
        V3Http.Require(request.Button, "button");
        await V3Http.SendResult(HttpContext, await requests.RunOnce(request.RequestId, $"dialogs.answer {id} {request.Button}",
            () => dialogs.AnswerAsync(id, request.Button)));
    }

    [Route(HttpVerbs.Post, "/dialogs/{id}/close")]
    public async Task Close(string id)
    {
        CloseRequest request = await V3Http.ReadBody<CloseRequest>(HttpContext);
        V3Http.Require(request.RequestId, "requestId");
        await V3Http.SendResult(HttpContext, await requests.RunOnce(request.RequestId, $"dialogs.close {id}",
            () => dialogs.CloseAsync(id)));
    }
}
