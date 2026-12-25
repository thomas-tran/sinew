using System;
using Microsoft.Extensions.Logging;

namespace Sinew.Transport.AzureEventHubs;

internal static partial class EventHubsLog
{
    [LoggerMessage(EventId = 600, Level = LogLevel.Warning, Message = "Reading {Entity} (partition {Partition}) failed during {Operation}; the client retries.")]
    public static partial void ReceiveFailed(ILogger logger, Exception exception, string entity, string partition, string operation);

    [LoggerMessage(EventId = 601, Level = LogLevel.Warning, Message = "Partition {Partition} of {Entity} was lost with {Running} events being handled. Their handlers were cancelled; the new owner of the partition gets the events again.")]
    public static partial void PartitionLost(ILogger logger, string entity, string partition, int running);

    [LoggerMessage(EventId = 602, Level = LogLevel.Warning, Message = "Saving the checkpoint of partition {Partition} of {Entity} failed; retrying at the next interval. Until it succeeds a restart repeats the events after the last saved one.")]
    public static partial void CheckpointFailed(ILogger logger, Exception exception, string entity, string partition);

    [LoggerMessage(EventId = 603, Level = LogLevel.Warning, Message = "The handler for event {SequenceNumber} (message {MessageId}) of partition {Partition} of {Entity} failed before settling. The event is delivered again.")]
    public static partial void SinkFailed(ILogger logger, Exception exception, string entity, string partition, long sequenceNumber, string messageId);

    [LoggerMessage(EventId = 604, Level = LogLevel.Warning, Message = "Event {SequenceNumber} (message {MessageId}) of partition {Partition} of {Entity} was rejected as {Reason}. Event Hubs has no dead-letter queue: the event is skipped and stays in the event hub until its retention ends.")]
    public static partial void Rejected(ILogger logger, string entity, string partition, long sequenceNumber, string messageId, string reason);

    [LoggerMessage(EventId = 605, Level = LogLevel.Error, Message = "Event {SequenceNumber} of partition {Partition} of {Entity} cannot be read as a message ({Problem}). It is skipped and stays in the event hub until its retention ends.")]
    public static partial void Unreadable(ILogger logger, string entity, string partition, long sequenceNumber, string problem);

    [LoggerMessage(EventId = 606, Level = LogLevel.Error, Message = "The consumer of {Entity} stopped receiving: {Reason}.")]
    public static partial void ConsumerFaulted(ILogger logger, string entity, string reason);

    [LoggerMessage(EventId = 607, Level = LogLevel.Warning, Message = "Stopping the consumer of {Entity} failed. Its partitions become available to other instances when their assignment expires.")]
    public static partial void StopFailed(ILogger logger, Exception exception, string entity);
}
