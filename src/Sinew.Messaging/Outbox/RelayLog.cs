using System;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

internal static partial class Log
{
    [LoggerMessage(EventId = 100, Level = LogLevel.Warning, Message = "Relay {Instance} could not send a batch; the rows are released and the shard backs off.")]
    public static partial void SendFailed(ILogger logger, Exception exception, string instance);

    [LoggerMessage(EventId = 101, Level = LogLevel.Error, Message = "Relay {Instance} cycle failed; retrying with backoff.")]
    public static partial void CycleFailed(ILogger logger, Exception exception, string instance);

    [LoggerMessage(EventId = 102, Level = LogLevel.Error, Message = "Relay {Instance} cannot prepare a row of outbox shard {Shard} for sending. The shard is blocked and backs off; other shards continue. Repair or remove the row (see the outbox runbook), or upgrade the relay if a newer build wrote it.")]
    public static partial void ShardUnpreparable(ILogger logger, Exception exception, string instance, int shard);

    [LoggerMessage(EventId = 104, Level = LogLevel.Error, Message = "Relay {Instance}: the sender for {Destination} reported batch indexes {Failed} of {Count} as not accepted, but not every index after the first of them, so it accepted a message after one it did not. The relay resends from the first failed index, and a key's order in this batch may be broken. A sender must accept a prefix of the batch.")]
    public static partial void SenderAcceptedAfterAFailure(ILogger logger, string instance, string destination, string failed, int count);

    [LoggerMessage(EventId = 105, Level = LogLevel.Warning, Message = "Relay {Instance} could not {Action} while stopping or cancelling. The claim or lease lapses on its own and the next owner then takes the rows.")]
    public static partial void ReleaseFailed(ILogger logger, Exception exception, string instance, string action);

    [LoggerMessage(EventId = 106, Level = LogLevel.Error, Message = "Relay {Instance} moved a damaged row of outbox shard {Shard} to the quarantine as {QuarantineId} and goes on with the shard. Later messages of its ordering key are sent without it. Release or discard the record (see the outbox runbook).")]
    public static partial void RowQuarantined(ILogger logger, string instance, int shard, string quarantineId);

    [LoggerMessage(EventId = 107, Level = LogLevel.Error, Message = "Relay {Instance} could not move a damaged row of outbox shard {Shard} to the quarantine. The row stays in the outbox, and the shard is blocked and backs off; other shards continue.")]
    public static partial void RowNotQuarantined(ILogger logger, Exception exception, string instance, int shard);
}
