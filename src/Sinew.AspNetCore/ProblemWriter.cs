using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.AspNetCore;

/// <summary>Writes a failure as RFC 9457 problem details, through <see cref="IProblemDetailsService"/> so an application's customization applies.</summary>
internal static class ProblemWriter
{
    public static async ValueTask WriteAsync(HttpContext context, HttpFailure failure, string routeId)
    {
        if (failure.Status == StatusCodes.Status401Unauthorized && !await ChallengeAsync(context).ConfigureAwait(false))
        {
            return;
        }

        context.Response.StatusCode = failure.Status;
        var problem = CreateProblem(context, failure, routeId);

        var service = context.RequestServices.GetService<IProblemDetailsService>();
        if (service is not null
            && await service.TryWriteAsync(new ProblemDetailsContext { HttpContext = context, ProblemDetails = problem }).ConfigureAwait(false))
        {
            return;
        }

        await TypedResults.Problem(problem).ExecuteAsync(context).ConfigureAwait(false);
    }

    // The authentication handler decides what an unauthenticated client must do: a bearer handler sets WWW-Authenticate,
    // a cookie handler redirects. Only a plain 401 gets a problem body; a redirect keeps its own response.
    private static async ValueTask<bool> ChallengeAsync(HttpContext context)
    {
        var schemes = context.RequestServices.GetService<IAuthenticationSchemeProvider>();
        if (schemes is null || await schemes.GetDefaultChallengeSchemeAsync().ConfigureAwait(false) is null)
        {
            return true;
        }

        await context.ChallengeAsync().ConfigureAwait(false);
        return !context.Response.HasStarted && context.Response.StatusCode == StatusCodes.Status401Unauthorized;
    }

    private static ProblemDetails CreateProblem(HttpContext context, HttpFailure failure, string routeId)
    {
        var problem = failure.Errors is { } errors
            ? new HttpValidationProblemDetails(new Dictionary<string, string[]>(errors))
            : new ProblemDetails();
        problem.Status = failure.Status;
        problem.Detail = failure.Detail;
        problem.Extensions["traceId"] = Activity.Current?.Id ?? context.TraceIdentifier;
        problem.Extensions["route"] = routeId;
        problem.Extensions["failure"] = failure.Kind.ToString();
        if (failure.Code is not null)
        {
            problem.Extensions["code"] = failure.Code;
        }

        return problem;
    }
}
