using System.Collections.Generic;
using System.Diagnostics.Metrics;

namespace Sinew.Transport.AzureStorageQueues;

/// <summary>The counters of the adapter, on the <c>Sinew</c> meter. Instruments cost nothing without a listener.</summary>
internal sealed class StorageQueuesTelemetry
{
    public const string MessagingSystem = "azure_storage_queues";

    private readonly Counter<long> _leaseLost;

    public StorageQueuesTelemetry(IMeterFactory? meterFactory)
    {
        // The meter name is the core's: one Sinew meter, whichever package emits.
        var meter = meterFactory?.Create("Sinew") ?? new Meter("Sinew");
        _leaseLost = meter.CreateCounter<long>("sinew.consumer.lease.lost", "{lease}", "Message locks or partition assignments lost mid-handler.");
    }

    public void LeaseLost(string queue) =>
        _leaseLost.Add(
            1,
            new KeyValuePair<string, object?>("messaging.system", MessagingSystem),
            new KeyValuePair<string, object?>("messaging.destination.name", queue));
}
