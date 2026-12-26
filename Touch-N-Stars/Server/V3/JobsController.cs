using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using EmbedIO.WebApi;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3;

/// <summary>Reads and cancels the jobs of the topic <c>jobs</c>. Canceling twice does nothing, so it needs no request id.</summary>
public class JobsController : WebApiController
{
    private readonly Jobs jobs;

    internal JobsController(Jobs jobs)
    {
        this.jobs = jobs;
    }

    [Route(HttpVerbs.Get, "/jobs/{id}")]
    public Task Read(string id) => V3Http.SendResult(HttpContext, jobs.Get(id));

    [Route(HttpVerbs.Delete, "/jobs/{id}")]
    public Task Cancel(string id) => V3Http.SendResult(HttpContext, jobs.Cancel(id));
}
