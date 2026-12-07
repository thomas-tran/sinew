using System;
using Microsoft.Extensions.Logging;

namespace Sinew.Transport.AzureStorageQueues;

internal static partial class StorageQueuesLog
{
    [LoggerMessage(EventId = 300, Level = LogLevel.Warning, Message = "Polling queue {Queue} failed; retrying with backoff.")]
    public static partial void PollFailed(ILogger logger, Exception exception, string queue);

    [LoggerMessage(EventId = 301, Level = LogLevel.Warning, Message = "The lease on message {MessageId} in queue {Queue} was lost ({Reason}). The handler was cancelled; the message is or will be redelivered.")]
    public static partial void LeaseLost(ILogger logger, string queue, string messageId, string reason);

    [LoggerMessage(EventId = 302, Level = LogLevel.Warning, Message = "Renewing the lease on message {MessageId} in queue {Queue} failed; retrying at the next interval.")]
    public static partial void RenewFailed(ILogger logger, Exception exception, string queue, string messageId);

    [LoggerMessage(EventId = 303, Level = LogLevel.Warning, Message = "Settling message {MessageId} in queue {Queue} failed. It becomes visible again when its lease lapses.")]
    public static partial void SettleFailed(ILogger logger, Exception exception, string queue, string messageId);

    [LoggerMessage(EventId = 304, Level = LogLevel.Error, Message = "Message {MessageId} in queue {Queue} (delivery {DeliveryCount}) is not a Sinew message: {Detail} It is hidden for {HideSeconds} seconds, not deleted.")]
    public static partial void Undecodable(ILogger logger, string queue, string messageId, long deliveryCount, string detail, int hideSeconds);

    [LoggerMessage(EventId = 305, Level = LogLevel.Warning, Message = "Message {MessageId} in queue {Queue} was rejected as {Reason} and deleted. Storage Queues has no dead-letter queue, so the message content is gone from the broker.")]
    public static partial void RejectedAndDeleted(ILogger logger, string queue, string messageId, string reason);

    [LoggerMessage(EventId = 306, Level = LogLevel.Warning, Message = "The handler for message {MessageId} in queue {Queue} failed before settling. The message returns when its lease lapses.")]
    public static partial void SinkFailed(ILogger logger, Exception exception, string queue, string messageId);

    [LoggerMessage(EventId = 330, Level = LogLevel.Error, Message = "The polling loop of queue {Queue} died with an unexpected error and delivers nothing more. The host replaces the receiver.")]
    public static partial void PumpFaulted(ILogger logger, Exception exception, string queue);
}
