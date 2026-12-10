using System.Collections.Generic;
using System.Diagnostics.Metrics;

namespace Sinew.Transport.RabbitMq;

/// <summary>The counters of the adapter, on the <c>Sinew</c> meter. Instruments cost nothing without a listener.</summary>
internal sealed class RabbitMqTelemetry
{
    public const string MessagingSystem = "rabbitmq";

    private readonly Counter<long> _leaseLost;

    public RabbitMqTelemetry(IMeterFactory? meterFactory)
    {
        var meter = meterFactory?.Create("Sinew") ?? new Meter("Sinew");
        _leaseLost = meter.CreateCounter<long>("sinew.consumer.lease.lost", "{lease}", "Message locks or partition assignments lost mid-handler.");
    }

    public void LeaseLost(string queue) =>
        _leaseLost.Add(
            1,
            new KeyValuePair<string, object?>("messaging.system", MessagingSystem),
            new KeyValuePair<string, object?>("messaging.destination.name", queue));
}
