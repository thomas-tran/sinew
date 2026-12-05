using System;
using Microsoft.Extensions.Logging;

namespace Sinew.AspNetCore;

internal static partial class Log
{
    [LoggerMessage(EventId = 100, Level = LogLevel.Error, Message = "Evaluating policy {Policy} threw. The caller is denied; check that the policy exists and that its handlers do not fail.")]
    public static partial void PolicyEvaluationFailed(this ILogger logger, string policy, Exception exception);
}
