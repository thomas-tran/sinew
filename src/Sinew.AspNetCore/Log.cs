using System;
using Microsoft.Extensions.Logging;

namespace Sinew.AspNetCore;

internal static partial class Log
{
    [LoggerMessage(EventId = 100, Level = LogLevel.Error, Message = "Evaluating policy {Policy} threw. The caller is denied; check that the policy exists and that its handlers do not fail.")]
    public static partial void PolicyEvaluationFailed(this ILogger logger, string policy, Exception exception);

    [LoggerMessage(EventId = 101, Level = LogLevel.Error, Message = "Route {Route} uses WithIdempotency() but no IdempotentExecutor is registered. Call AddSinewMessaging() with a store that supports receipts.")]
    public static partial void IdempotencyNotConfigured(this ILogger logger, string route);
}
