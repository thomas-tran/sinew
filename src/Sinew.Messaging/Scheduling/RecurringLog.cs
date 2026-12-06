using System;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

internal static partial class RecurringLog
{
    [LoggerMessage(EventId = 300, Level = LogLevel.Error, Message = "A recurring schedule tick failed. The occurrence stays due and the next tick retries it.")]
    public static partial void TickFailed(ILogger logger, Exception exception);
}
