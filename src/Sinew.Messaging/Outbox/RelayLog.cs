using System;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

internal static partial class Log
{
    [LoggerMessage(EventId = 100, Level = LogLevel.Warning, Message = "Relay {Instance} could not send a batch; the rows are released and the shard backs off.")]
    public static partial void SendFailed(ILogger logger, Exception exception, string instance);

    [LoggerMessage(EventId = 101, Level = LogLevel.Error, Message = "Relay {Instance} cycle failed; retrying with backoff.")]
    public static partial void CycleFailed(ILogger logger, Exception exception, string instance);
}
