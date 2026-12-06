using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;

namespace Sinew.Messaging;

/// <summary>The counters of the messaging core, on the <c>Sinew</c> meter. Instruments cost nothing without a listener.</summary>
internal sealed class MessagingTelemetry
{
    public const string MeterName = "Sinew";

    private readonly Counter<long> _relaySent;
    private readonly Counter<long> _leaseLost;
    private readonly Counter<long> _duplicates;
    private readonly Counter<long> _consumerHandled;

    public MessagingTelemetry(IMeterFactory? meterFactory)
    {
        // Without a factory the meter lives as long as the process, like any static meter.
        var meter = meterFactory?.Create(MeterName) ?? new Meter(MeterName);
        _relaySent = meter.CreateCounter<long>("sinew.relay.sent", "{message}", "Messages the broker accepted from the relay.");
        _leaseLost = meter.CreateCounter<long>("sinew.relay.lease.lost", "{lease}", "Relay leases lost or fenced.");
        _duplicates = meter.CreateCounter<long>("sinew.duplicates", "{message}", "Duplicates detected, per idempotency layer.");
        _consumerHandled = meter.CreateCounter<long>("sinew.consumer.handled", "{message}", "Messages settled by a consumer, per outcome.");
    }

    public void RelaySent(long count, int shard) =>
        _relaySent.Add(count, new KeyValuePair<string, object?>("sinew.shard", shard));

    public void LeaseLost(int shard) =>
        _leaseLost.Add(1, new KeyValuePair<string, object?>("sinew.shard", shard));

    public void Duplicate(string layer, string consumer) =>
        _duplicates.Add(1, new KeyValuePair<string, object?>("sinew.layer", layer), new KeyValuePair<string, object?>("sinew.consumer", consumer));

    public void ConsumerHandled(string consumer, string outcome) =>
        _consumerHandled.Add(1, new KeyValuePair<string, object?>("sinew.consumer", consumer), new KeyValuePair<string, object?>("sinew.outcome", outcome));
}
