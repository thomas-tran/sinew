using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.AspNetCore;

/// <summary>Adds Sinew to the request pipeline.</summary>
public static class SinewApplicationBuilderExtensions
{
    /// <summary>
    /// Gives the endpoints that Sinew did not map, such as MVC controllers and hand-written minimal API handlers, the caller that a
    /// route mapped with <c>MapCommand</c> or <c>MapQuery</c> has, so they can inject <see cref="IDispatcher"/>. The rules are the same:
    /// a request that is not authenticated has no caller, and its dispatches are denied.
    /// </summary>
    /// <remarks>
    /// The caller is set just before the endpoint runs, after authentication and authorization, wherever this call is in the pipeline.
    /// It must come after <c>UseRouting</c> when the application calls that itself. A caller that is already set for the request is kept.
    /// Middleware that dispatches, a SignalR hub method (which has a scope of its own) and a request that matches no endpoint get no caller.
    /// </remarks>
    /// <param name="app">The application.</param>
    /// <returns>The same application.</returns>
    /// <exception cref="InvalidOperationException">Sinew is not registered.</exception>
    public static IApplicationBuilder UseSinewCaller(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        if (app.ApplicationServices.GetService<IServiceProviderIsService>()?.IsService(typeof(ICallerContextAccessor)) != true)
        {
            throw new InvalidOperationException("Cannot set the caller of a request: Sinew is not registered. Call services.AddSinew() before building the application.");
        }

        return app.Use(static (context, next) =>
        {
            if (context.GetEndpoint() is { RequestDelegate: { } run } endpoint && endpoint.Metadata.GetMetadata<RouteIdMetadata>() is null)
            {
                context.SetEndpoint(WithCaller(endpoint, run));
            }

            return next(context);
        });
    }

    // Replacing the endpoint, instead of reading the user here, makes a wrong order harmless: authorization can still change the user
    // after this middleware, when the endpoint names its own authentication scheme.
    private static Endpoint WithCaller(Endpoint endpoint, RequestDelegate run)
    {
        RequestDelegate withCaller = context =>
        {
            SetCaller(context, endpoint);
            return run(context);
        };

        return endpoint is RouteEndpoint route
            ? new RouteEndpoint(withCaller, route.RoutePattern, route.Order, route.Metadata, route.DisplayName)
            : new Endpoint(withCaller, endpoint.Metadata, endpoint.DisplayName);
    }

    private static void SetCaller(HttpContext context, Endpoint endpoint)
    {
        var accessor = context.RequestServices.GetRequiredService<ICallerContextAccessor>();
        if (!accessor.HasCaller && HttpCaller.From(context, endpoint.DisplayName ?? "unnamed endpoint") is { } caller)
        {
            accessor.Set(caller);
        }
    }
}
