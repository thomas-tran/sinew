using System;
using Microsoft.Extensions.Logging;

namespace Sinew.Transport.AzureServiceBus;

internal static partial class ServiceBusLog
{
    [LoggerMessage(EventId = 400, Level = LogLevel.Warning, Message = "Receiving from {Entity} failed; retrying with backoff.")]
    public static partial void ReceiveFailed(ILogger logger, Exception exception, string entity);

    [LoggerMessage(EventId = 401, Level = LogLevel.Warning, Message = "The lock on message {MessageId} in {Entity} was lost ({Reason}). The handler was cancelled; the message is or will be redelivered.")]
    public static partial void LockLost(ILogger logger, string entity, string messageId, string reason);

    [LoggerMessage(EventId = 402, Level = LogLevel.Warning, Message = "Renewing the lock on message {MessageId} in {Entity} failed; retrying at the next interval.")]
    public static partial void RenewFailed(ILogger logger, Exception exception, string entity, string messageId);

    [LoggerMessage(EventId = 403, Level = LogLevel.Warning, Message = "Settling message {MessageId} in {Entity} failed. It becomes available again when its lock runs out.")]
    public static partial void SettleFailed(ILogger logger, Exception exception, string entity, string messageId);

    [LoggerMessage(EventId = 404, Level = LogLevel.Warning, Message = "The handler for message {MessageId} in {Entity} failed before settling. The message is abandoned for redelivery.")]
    public static partial void SinkFailed(ILogger logger, Exception exception, string entity, string messageId);

    [LoggerMessage(EventId = 405, Level = LogLevel.Warning, Message = "Message {MessageId} in {Entity} was dead-lettered as {Reason}.")]
    public static partial void DeadLettered(ILogger logger, string entity, string messageId, string reason);

    [LoggerMessage(EventId = 406, Level = LogLevel.Information, Message = "Created Service Bus {Kind} {Entity}.")]
    public static partial void EntityCreated(ILogger logger, string kind, string entity);

    [LoggerMessage(EventId = 407, Level = LogLevel.Information, Message = "No session was available on {Entity}; waiting for the next.")]
    public static partial void NoSession(ILogger logger, string entity);

    [LoggerMessage(EventId = 430, Level = LogLevel.Error, Message = "The receive loop of {Entity} died with an unexpected error and delivers nothing more. The host replaces the receiver.")]
    public static partial void PumpFaulted(ILogger logger, Exception exception, string entity);
}
