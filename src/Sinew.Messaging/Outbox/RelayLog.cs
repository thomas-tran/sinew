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
}
