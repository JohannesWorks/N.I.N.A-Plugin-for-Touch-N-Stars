using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using EmbedIO;
using EmbedIO.Routing;
using EmbedIO.WebApi;

namespace TouchNStars.Server.V3;

/// <summary>
/// <c>/api/v3</c>. EmbedIO notices a wrong method itself, but does not say which ones are allowed; the contract
/// wants them in the <c>Allow</c> header.
/// </summary>
internal sealed class V3ApiModule : WebApiModule
{
    private readonly List<(HttpVerbs Verb, RouteMatcher Path)> routes = new();

    public V3ApiModule(string baseRoute) : base(baseRoute)
    {
        this.HandleHttpException(V3Http.HandleHttpException).HandleUnhandledException(V3Http.HandleException);
    }

    public V3ApiModule Add<TController>(Func<TController> create) where TController : WebApiController
    {
        RegisterController(create);
        routes.AddRange(typeof(TController).GetMethods()
            .SelectMany(method => method.GetCustomAttributes<RouteAttribute>())
            .Select(route => (route.Verb, route.Matcher)));
        return this;
    }

    protected override Task OnMethodNotAllowedAsync(IHttpContext context) =>
        throw V3Http.MethodNotAllowed(context, routes
            .Where(route => route.Path.Match(context.RequestedPath) != null)
            .Select(route => route.Verb));
}
