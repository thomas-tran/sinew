using System;
using System.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Sinew.Hosting.AzureContainerApps;

/// <summary>Maps the endpoints that the health probes of Azure Container Apps call.</summary>
public static class Probes
{
    /// <summary>The path for the startup and liveness probes.</summary>
    public const string LivenessPath = "/health/live";

    /// <summary>The path for the readiness probe.</summary>
    public const string ReadinessPath = "/health/ready";

    /// <summary>The tag that adds a health check of your own to readiness.</summary>
    public const string ReadyTag = "ready";

    internal const string StoreCheck = "sinew-store";

    /// <summary>
    /// Maps <see cref="LivenessPath"/>, which answers as soon as the process serves requests, and <see cref="ReadinessPath"/>, which also
    /// needs the message store. Liveness leaves the store out on purpose: a restart does not repair a database, and restarting every
    /// replica during an outage makes it longer. Both allow anonymous callers, because a probe cannot sign in, and answer with a status word only.
    /// </summary>
    /// <param name="endpoints">The application.</param>
    /// <param name="port">
    /// The port the probes use. On any other port the paths are not found. Give the probes a port that is not the ingress target port and
    /// nobody outside the environment can reach them; otherwise anyone who can call the application can make it open a store transaction.
    /// </param>
    /// <returns>The same endpoint route builder.</returns>
    /// <exception cref="InvalidOperationException"><c>UseAzureContainerApps</c> was not called, so readiness would check nothing.</exception>
    public static IEndpointRouteBuilder MapSinewProbes(this IEndpointRouteBuilder endpoints, int? port = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var registrations = endpoints.ServiceProvider.GetService<IOptions<HealthCheckServiceOptions>>()?.Value.Registrations;
        if (registrations is null || registrations.All(check => check.Name != StoreCheck))
        {
            throw new InvalidOperationException("MapSinewProbes needs the readiness check that UseAzureContainerApps registers. Call UseAzureContainerApps() in AddSinewMessaging().");
        }

        Map(endpoints, LivenessPath, static _ => false, port);
        Map(endpoints, ReadinessPath, static check => check.Tags.Contains(ReadyTag), port);
        return endpoints;
    }

    private static void Map(IEndpointRouteBuilder endpoints, string path, Func<HealthCheckRegistration, bool> checks, int? port)
    {
        var endpoint = endpoints.MapHealthChecks(path, new HealthCheckOptions { Predicate = checks }).AllowAnonymous();
        if (port is { } probePort)
        {
            endpoint.Add(builder => builder.RequestDelegate = OnlyOn(probePort, builder.RequestDelegate!));
        }
    }

    // The port the connection arrived on. RequireHost would compare the Host header, which the client chooses.
    private static RequestDelegate OnlyOn(int port, RequestDelegate next) => context =>
    {
        if (context.Connection.LocalPort == port)
        {
            return next(context);
        }

        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return System.Threading.Tasks.Task.CompletedTask;
    };
}
