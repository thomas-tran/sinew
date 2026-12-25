using System;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

internal static partial class ConsumerLog
{
    [LoggerMessage(EventId = 200, Level = LogLevel.Warning, Message = "Consumer {Consumer} failed at {Stage} for message {MessageId} on delivery {DeliveryCount}.")]
    public static partial void HandlerFailed(ILogger logger, Exception exception, string consumer, string stage, string messageId, int deliveryCount);

    [LoggerMessage(EventId = 201, Level = LogLevel.Warning, Message = "Consumer {Consumer} rejected a message as {Reason}: {Detail}")]
    public static partial void Rejected(ILogger logger, string consumer, string reason, string detail);

    [LoggerMessage(EventId = 202, Level = LogLevel.Warning, Message = "Consumer {Consumer}: the OnFailed hook threw. The consumer's decision for the message stands.")]
    public static partial void FailedHookThrew(ILogger logger, Exception exception, string consumer);

    [LoggerMessage(EventId = 203, Level = LogLevel.Warning, Message = "Consumer {Consumer}: renewing the message lease while a hook ran failed. The hook continues; the transport's own lease handling applies.")]
    public static partial void LeaseRenewalFailed(ILogger logger, Exception exception, string consumer);

    [LoggerMessage(EventId = 204, Level = LogLevel.Warning, Message = "Consumer {Consumer}: renewing the lease of a message it is holding for a batch or an ordering key failed. The message stays held; the transport's own lease handling applies.")]
    public static partial void HeldLeaseRenewalFailed(ILogger logger, Exception exception, string consumer);

    [LoggerMessage(EventId = 205, Level = LogLevel.Warning, Message = "Consumer {Consumer} rejected a message ({Reason}) whose ID is already in its quarantine, so this copy was not kept. That is expected for a redelivery; for a different message it means two messages were sent with one ID.")]
    public static partial void AlreadyQuarantined(ILogger logger, string consumer, string reason);
}
