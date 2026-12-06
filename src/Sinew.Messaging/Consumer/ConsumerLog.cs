using System;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

internal static partial class ConsumerLog
{
    [LoggerMessage(EventId = 200, Level = LogLevel.Warning, Message = "Consumer {Consumer} failed to handle message {MessageId} on delivery {DeliveryCount}.")]
    public static partial void HandlerFailed(ILogger logger, Exception exception, string consumer, string messageId, int deliveryCount);

    [LoggerMessage(EventId = 201, Level = LogLevel.Warning, Message = "Consumer {Consumer} rejected a message as {Reason}: {Detail}")]
    public static partial void Rejected(ILogger logger, string consumer, string reason, string detail);
}
