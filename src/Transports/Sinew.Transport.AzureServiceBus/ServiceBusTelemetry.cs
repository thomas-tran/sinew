using System.Collections.Generic;
using System.Diagnostics.Metrics;

namespace Sinew.Transport.AzureServiceBus;

/// <summary>The counters of the adapter, on the <c>Sinew</c> meter. Instruments cost nothing without a listener.</summary>
internal sealed class ServiceBusTelemetry
{
    // The OpenTelemetry messaging.system value for Azure Service Bus.
    public const string MessagingSystem = "servicebus";

    private readonly Counter<long> _lockLost;

    public ServiceBusTelemetry(IMeterFactory? meterFactory)
    {
        // The meter name is the core's: one Sinew meter, whichever package emits.
        var meter = meterFactory?.Create("Sinew") ?? new Meter("Sinew");
        _lockLost = meter.CreateCounter<long>("sinew.consumer.lease.lost", "{lease}", "Message locks or partition assignments lost mid-handler.");
    }

    public void LockLost(string entity) =>
        _lockLost.Add(
            1,
            new KeyValuePair<string, object?>("messaging.system", MessagingSystem),
            new KeyValuePair<string, object?>("messaging.destination.name", entity));
}
