using System;
using Microsoft.Extensions.Logging;

namespace Sinew.AspNetCore;

internal static partial class Log
{
    [LoggerMessage(EventId = 100, Level = LogLevel.Error, Message = "Evaluating policy {Policy} threw. The caller is denied; check that the policy exists and that its handlers do not fail.")]
    public static partial void PolicyEvaluationFailed(this ILogger logger, string policy, Exception exception);

    [LoggerMessage(EventId = 104, Level = LogLevel.Warning, Message = "Policy {Policy} names authentication schemes. Sinew checks its requirements against the caller it already has and does not run the schemes, so also put RequireAuthorization with this policy on the endpoint.")]
    public static partial void PolicySchemesIgnored(this ILogger logger, string policy);

    [LoggerMessage(EventId = 102, Level = LogLevel.Warning, Message = "Denied an app-only token from application {ApplicationId} on route {Route} ({Reason}). Add the application to EntraAppOnlyOptions.AllowedApplications if it should call this service.")]
    public static partial void AppOnlyDenied(this ILogger logger, string applicationId, string route, string reason);

    [LoggerMessage(EventId = 103, Level = LogLevel.Warning, Message = "An app-only token from application {ApplicationId} on route {Route} would be denied ({Reason}). The call was let through because Entra app-only callers are in report-only mode.")]
    public static partial void AppOnlyWouldBeDenied(this ILogger logger, string applicationId, string route, string reason);

    [LoggerMessage(EventId = 101, Level = LogLevel.Error, Message = "Route {Route} uses WithIdempotency() but no IdempotentExecutor is registered. Call AddSinewMessaging() with a store that supports receipts.")]
    public static partial void IdempotencyNotConfigured(this ILogger logger, string route);
}
