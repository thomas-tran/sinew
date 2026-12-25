using System.Collections.Generic;
using System.Diagnostics.Metrics;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>The counters of the adapter, on the <c>Sinew</c> meter. Instruments cost nothing without a listener.</summary>
internal sealed class EventHubsTelemetry
{
    // The OpenTelemetry messaging.system value for Azure Event Hubs.
    public const string MessagingSystem = "eventhubs";

    private readonly Counter<long> _leaseLost;
    private readonly Counter<long> _unreadable;

    public EventHubsTelemetry(IMeterFactory? meterFactory)
    {
        // The meter name is the core's: one Sinew meter, whichever package emits.
        var meter = meterFactory?.Create("Sinew") ?? new Meter("Sinew");
        _leaseLost = meter.CreateCounter<long>("sinew.consumer.lease.lost", "{lease}", "Message locks or partition assignments lost mid-handler.");
        _unreadable = meter.CreateCounter<long>("sinew.consumer.unreadable", "{message}", "Received events that are not a message at all and were skipped without reaching a consumer.");
    }

    public void LeaseLost(string hub) => _leaseLost.Add(1, SystemTag, HubTag(hub));

    public void Unreadable(string hub) => _unreadable.Add(1, SystemTag, HubTag(hub));

    private static KeyValuePair<string, object?> SystemTag => new("messaging.system", MessagingSystem);

    private static KeyValuePair<string, object?> HubTag(string hub) => new("messaging.destination.name", hub);
}
