using System;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace Sinew.Store.CosmosDb;

/// <summary>What the store reports: one counter on the <c>Sinew</c> meter and one log event.</summary>
internal sealed partial class CosmosDbTelemetry
{
    private readonly Counter<long> _sequenceConflicts;
    private readonly ILogger? _logger;

    public CosmosDbTelemetry(IMeterFactory? meterFactory = null, ILogger<CosmosDbMessageStore>? logger = null)
    {
        // The meter name is the core's: one Sinew meter, whichever package emits.
        var meter = meterFactory?.Create("Sinew") ?? new Meter("Sinew");
        _sequenceConflicts = meter.CreateCounter<long>(
            "sinew.cosmosdb.sequence.conflicts", "{conflict}", "Commits of outbox messages that were repeated because another process committed first.");
        _logger = logger;
    }

    public void SequenceConflict() => _sequenceConflicts.Add(1);

    public void RollbackIncomplete(int locks, Exception exception)
    {
        if (_logger is not null)
        {
            LogRollbackIncomplete(_logger, locks, exception.GetType().Name);
        }
    }

    [LoggerMessage(EventId = 560, Level = LogLevel.Warning, Message = "A rolled back transaction could not release all of its {Locks} locks and holds ({Failure}). The same messages wait until those expire (CosmosDbStoreOptions.LockDuration).")]
    private static partial void LogRollbackIncomplete(ILogger logger, int locks, string failure);
}
