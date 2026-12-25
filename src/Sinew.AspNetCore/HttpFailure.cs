using System.Collections.Generic;
using Microsoft.AspNetCore.Http;

namespace Sinew.AspNetCore;

/// <summary>What the client is told about a failure: the HTTP status and the parts of the problem that are safe to show.</summary>
/// <param name="Status">The HTTP status code.</param>
/// <param name="Kind">The failure kind, reported in the <c>failure</c> extension.</param>
/// <param name="Detail">A message that contains no policy names, exception text or personal data, or <see langword="null"/>.</param>
/// <param name="Errors">Per-field errors of an invalid request, or <see langword="null"/>.</param>
/// <param name="Code">The machine-readable code reported in the <c>code</c> extension, or <see langword="null"/> to omit it. Never set for a denial or an error, whose codes can name a policy or an internal cause.</param>
internal sealed record HttpFailure(int Status, FailureKind Kind, string? Detail, IReadOnlyDictionary<string, string[]>? Errors = null, string? Code = null)
{
    private const string DeadlineExpired = "deadline-expired";
    private const string InvalidCode = "invalid";
    private const string RouteNotFound = "route-not-found";

    private static readonly IReadOnlyDictionary<string, string[]> NoErrors = new Dictionary<string, string[]>();

    /// <summary>
    /// Maps a dispatch failure to HTTP. The binding owns this table and does not use <see cref="DispatchProblem.Status"/>,
    /// which is a hint for hosts without an HTTP mapping of their own.
    /// </summary>
    /// <param name="problem">The failure the dispatcher returned.</param>
    /// <param name="authenticated"><see langword="true"/> when the request carried verified credentials.</param>
    /// <param name="showErrorDetail"><see langword="true"/> to include the detail of an <see cref="FailureKind.Error"/> and of a missing route, in Development.</param>
    public static HttpFailure From(DispatchProblem problem, bool authenticated, bool showErrorDetail) => problem.Kind switch
    {
        FailureKind.Invalid => new(StatusCodes.Status400BadRequest, problem.Kind, problem.Detail, problem.Errors ?? NoErrors, problem.Code),
        FailureKind.Denied => Denied(authenticated),

        // The detail names a message type and a method to call: advice for the developer of the service, not for its client.
        FailureKind.NotFound when problem.Code == RouteNotFound && !showErrorDetail => new(StatusCodes.Status404NotFound, problem.Kind, null, Code: problem.Code),
        FailureKind.NotFound => new(StatusCodes.Status404NotFound, problem.Kind, problem.Detail, Code: problem.Code),
        FailureKind.Conflict => new(StatusCodes.Status409Conflict, problem.Kind, problem.Detail, Code: problem.Code),
        FailureKind.Shed => new(problem.Code == DeadlineExpired ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status503ServiceUnavailable, problem.Kind, problem.Detail, Code: problem.Code),
        _ => new(StatusCodes.Status500InternalServerError, FailureKind.Error, showErrorDetail ? problem.Detail : null),
    };

    /// <summary>An anonymous caller is told to authenticate; an authenticated one is refused. Neither learns which policy applies.</summary>
    public static HttpFailure Denied(bool authenticated) => authenticated
        ? new(StatusCodes.Status403Forbidden, FailureKind.Denied, "The caller may not use this route.")
        : new(StatusCodes.Status401Unauthorized, FailureKind.Denied, "Authentication is required.");

    public static HttpFailure BadRequest(string field, string message) =>
        new(StatusCodes.Status400BadRequest, FailureKind.Invalid, null, new Dictionary<string, string[]> { [field] = [message] }, InvalidCode);
}
