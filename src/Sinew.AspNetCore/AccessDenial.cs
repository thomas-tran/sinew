using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sinew.Infrastructure;

namespace Sinew.AspNetCore;

/// <summary>Reports a request that is refused before it reaches the dispatcher, the way the dispatcher reports its own refusals.</summary>
internal static class AccessDenial
{
    public const string NoCaller = "no-caller-context";
    public const string PolicyDenied = "policy-denied";
    public const string NoSubject = "no-subject";
    public const string CrossSiteRequest = "cross-site-request";

    public static void Report(HttpContext context, string route, string reason)
    {
        context.RequestServices.GetService<SinewTelemetry>()?.RecordDenied(route, reason);
        if (context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Sinew") is { } logger)
        {
            Infrastructure.Log.AccessDenied(logger, route, HttpCaller.IsAuthenticated(context.User) ? "authenticated" : "missing", reason);
        }
    }
}
