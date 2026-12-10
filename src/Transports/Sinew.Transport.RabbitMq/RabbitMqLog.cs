using System;
using Microsoft.Extensions.Logging;

namespace Sinew.Transport.RabbitMq;

internal static partial class RabbitMqLog
{
    [LoggerMessage(EventId = 500, Level = LogLevel.Warning, Message = "Message {MessageId} in queue {Queue} could not be settled ({Reason}). The broker returns it to the queue; the handler's work may run again.")]
    public static partial void SettleLost(ILogger logger, Exception exception, string queue, string messageId, string reason);

    [LoggerMessage(EventId = 501, Level = LogLevel.Warning, Message = "The handler for message {MessageId} in queue {Queue} failed before settling. The message is retried after a short wait.")]
    public static partial void SinkFailed(ILogger logger, Exception exception, string queue, string messageId);

    [LoggerMessage(EventId = 502, Level = LogLevel.Warning, Message = "Message {MessageId} in queue {Queue} was rejected as {Reason} and dropped. The dead-letter queue is off, so the message content is gone from the broker.")]
    public static partial void RejectedAndDropped(ILogger logger, string queue, string messageId, string reason);

    [LoggerMessage(EventId = 503, Level = LogLevel.Warning, Message = "Message {MessageId} in queue {Queue} asked to wait {Requested}, but an ordered queue waits at most {Held}. Raise MaxHeldRetry within the broker's consumer_timeout, or accept the shorter wait.")]
    public static partial void HeldRetryShortened(ILogger logger, string queue, string messageId, TimeSpan requested, TimeSpan held);

    [LoggerMessage(EventId = 504, Level = LogLevel.Warning, Message = "Message {MessageId} in queue {Queue} asked to wait {Requested}, but the longest retry step is {Step}. It waits {Step}.")]
    public static partial void RetryDelayClamped(ILogger logger, string queue, string messageId, TimeSpan requested, TimeSpan step);

    [LoggerMessage(EventId = 530, Level = LogLevel.Error, Message = "The consumer of queue {Queue} was stopped by the broker ({Reason}) and delivers nothing more. The host replaces the receiver.")]
    public static partial void ConsumerFaulted(ILogger logger, string queue, string reason);

    [LoggerMessage(EventId = 506, Level = LogLevel.Information, Message = "Declared the RabbitMQ {Kind} {Name}.")]
    public static partial void Declared(ILogger logger, string kind, string name);
}
