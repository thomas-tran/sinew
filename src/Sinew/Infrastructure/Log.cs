using System;
using Microsoft.Extensions.Logging;

namespace Sinew.Infrastructure;

internal static partial class Log
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "Route {Route} failed with an unhandled exception.")]
    public static partial void HandlerFailed(this ILogger logger, string route, Exception exception);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "Finally hook {Hook} of route {Route} failed. The original outcome is unchanged.")]
    public static partial void FinallyHookFailed(this ILogger logger, string route, string hook, Exception exception);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "A scope was created for the system caller, with the reason {Reason}.")]
    public static partial void SystemScopeCreated(this ILogger logger, string reason);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "Access to {Route} was denied for a {CallerKind} caller ({Reason}).")]
    public static partial void AccessDenied(this ILogger logger, string route, string callerKind, string reason);
}
