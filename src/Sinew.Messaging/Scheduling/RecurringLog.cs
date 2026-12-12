using System;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

internal static partial class RecurringLog
{
    [LoggerMessage(EventId = 300, Level = LogLevel.Error, Message = "A recurring schedule tick failed. The occurrence stays due and the next tick retries it.")]
    public static partial void TickFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 301, Level = LogLevel.Error, Message = "Recurring schedules could not be written to the message store at start. Retrying with backoff.")]
    public static partial void SyncFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 307, Level = LogLevel.Error, Message = "Recurring schedule {Schedule} could not stage its occurrence. It stays due and the next tick retries it; the other schedules still run.")]
    public static partial void FireFailed(ILogger logger, Exception exception, string schedule);
}
