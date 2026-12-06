using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;

namespace Sinew.Messaging;

/// <summary>The counters of the messaging core, on the <c>Sinew</c> meter. Instruments cost nothing without a listener.</summary>
internal sealed class MessagingTelemetry
{
    public const string MeterName = "Sinew";

    private readonly Counter<long> _staged;
    private readonly Counter<long> _scheduled;
    private readonly Counter<long> _scheduleCancelled;
    private readonly Counter<long> _recurringRuns;
    private readonly Counter<long> _idempotency;
    private readonly Counter<long> _relaySent;
    private readonly Counter<long> _leaseLost;
    private readonly Counter<long> _duplicates;
    private readonly Counter<long> _consumerHandled;
    private readonly Counter<long> _hookFailures;
    private readonly Counter<long> _quarantineAdded;
    private readonly Counter<long> _quarantineResolved;
    private readonly Counter<long> _sagaStarted;
    private readonly Counter<long> _sagaCompleted;
    private readonly Counter<long> _sagaTimeouts;
    private readonly Counter<long> _sagaStaleTimeouts;
    private readonly Counter<long> _sagaConflicts;
    private readonly Counter<long> _sagaLate;
    private readonly Counter<long> _sagaNotFound;
    private readonly Counter<long> _relayResent;
    private readonly Histogram<long> _relayBatchSize;
    private readonly Histogram<double> _relaySendDuration;
    private readonly Histogram<double> _relayLatency;
    private readonly Histogram<double> _consumerDuration;

    public MessagingTelemetry(IMeterFactory? meterFactory)
    {
        // Without a factory the meter lives as long as the process, like any static meter.
        var meter = meterFactory?.Create(MeterName) ?? new Meter(MeterName);
        _staged = meter.CreateCounter<long>("sinew.outbox.publish", "{message}", "Integration events PublishAsync staged, per staging mode. Counted at staging: a transaction that later rolls back still counted its events.");
        _scheduled = meter.CreateCounter<long>("sinew.schedule.scheduled", "{message}", "Messages scheduled, per staging mode. Counted at staging, like sinew.outbox.publish.");
        _scheduleCancelled = meter.CreateCounter<long>("sinew.schedule.cancelled", "{message}", "Cancel calls, per result: cancelled, or not-cancellable (unknown, already cancelled or already claimed).");
        _recurringRuns = meter.CreateCounter<long>("sinew.recurring.runs", "{run}", "Recurring occurrences handled, per outcome: run (on time), missed (late catch-up staged), skipped (late, not staged).");
        _idempotency = meter.CreateCounter<long>("sinew.idempotency.requests", "{request}", "Keyed requests handled by the idempotent executor, per outcome: executed, replayed, mismatch, in-progress, declined.");
        _relaySent = meter.CreateCounter<long>("sinew.relay.sent", "{message}", "Messages the broker accepted from the relay.");
        _leaseLost = meter.CreateCounter<long>("sinew.relay.lease.lost", "{lease}", "Relay leases lost or fenced.");
        _duplicates = meter.CreateCounter<long>("sinew.duplicates", "{message}", "Duplicates detected, per idempotency layer.");
        _consumerHandled = meter.CreateCounter<long>("sinew.consumer.handled", "{message}", "Messages settled by a consumer, per outcome.");
        _hookFailures = meter.CreateCounter<long>("sinew.consumer.hook.failures", "{failure}", "Consumer lifecycle hooks that threw, per hook: on-succeeded (the message is then not completed) or on-failed (the consumer's decision stands).");
        _quarantineAdded = meter.CreateCounter<long>("sinew.quarantine.added", "{message}", "Rejected messages written to the quarantine, per reason code. A redelivery of a message already quarantined is not counted.");
        _quarantineResolved = meter.CreateCounter<long>("sinew.quarantine.resolved", "{message}", "Quarantined messages an operator resolved, per resolution: replayed (handled) or discarded.");
        _sagaStarted = meter.CreateCounter<long>("sinew.saga.started", "{saga}", "Saga instances started.");
        _sagaCompleted = meter.CreateCounter<long>("sinew.saga.completed", "{saga}", "Saga instances completed.");
        _sagaTimeouts = meter.CreateCounter<long>("sinew.saga.timeouts", "{saga}", "Valid saga timeouts fired.");
        _sagaStaleTimeouts = meter.CreateCounter<long>("sinew.saga.timeout.stale", "{timeout}", "Timeout messages discarded as stale.");
        _sagaConflicts = meter.CreateCounter<long>("sinew.saga.conflicts", "{conflict}", "Optimistic-concurrency conflicts, retried.");
        _sagaLate = meter.CreateCounter<long>("sinew.saga.late_messages", "{message}", "Messages handled on a completed saga's tombstone.");
        _sagaNotFound = meter.CreateCounter<long>("sinew.saga.not_found", "{message}", "Messages that found no saga instance, per result.");
        _relayResent = meter.CreateCounter<long>("sinew.relay.resent", "{message}", "Rows sent after at least one earlier attempt failed. A send whose acknowledgement was lost to a crash is not counted: the store does not record it.");
        _relayBatchSize = meter.CreateHistogram<long>("sinew.relay.batch.size", "{message}", "Messages in a batch sent to the broker.");
        _relaySendDuration = meter.CreateHistogram<double>("sinew.relay.send.duration", "s", "Time the broker took to accept a batch.");
        _relayLatency = meter.CreateHistogram<double>("sinew.relay.latency", "s", "Time from staging to the broker accepting the message. Measured from the envelope time, which is set at staging, not at commit.");
        _consumerDuration = meter.CreateHistogram<double>("sinew.consumer.duration", "s", "Time a consumer took for a delivery: envelope checks, handler and commit. Recorded for every delivery that was settled.");
    }

    public void Staged(string staging) =>
        _staged.Add(1, new KeyValuePair<string, object?>("sinew.staging", staging));

    public void Scheduled(string staging) =>
        _scheduled.Add(1, new KeyValuePair<string, object?>("sinew.staging", staging));

    public void ScheduleCancelled(string result) =>
        _scheduleCancelled.Add(1, new KeyValuePair<string, object?>("sinew.result", result));

    public void RecurringRun(string name, string outcome) =>
        _recurringRuns.Add(1, new KeyValuePair<string, object?>("sinew.recurring", name), new KeyValuePair<string, object?>("outcome", outcome));

    public void IdempotentRequest(string outcome) =>
        _idempotency.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void RelaySent(long count, int shard) =>
        _relaySent.Add(count, new KeyValuePair<string, object?>("sinew.shard", shard));

    public void LeaseLost(int shard) =>
        _leaseLost.Add(1, new KeyValuePair<string, object?>("sinew.shard", shard));

    public void Duplicate(string layer, string consumer) =>
        _duplicates.Add(1, new KeyValuePair<string, object?>("sinew.layer", layer), new KeyValuePair<string, object?>("sinew.consumer", consumer));

    public void ConsumerHandled(string consumer, string outcome) =>
        _consumerHandled.Add(1, new KeyValuePair<string, object?>("sinew.consumer", consumer), new KeyValuePair<string, object?>("sinew.outcome", outcome));

    public void HookFailed(string hook) =>
        _hookFailures.Add(1, new KeyValuePair<string, object?>("sinew.hook", hook));

    public void QuarantineAdded(string reason) =>
        _quarantineAdded.Add(1, new KeyValuePair<string, object?>("sinew.reason", reason));

    public void QuarantineResolved(string resolution) =>
        _quarantineResolved.Add(1, new KeyValuePair<string, object?>("sinew.resolution", resolution));

    public void RelayResent(long count, int shard) =>
        _relayResent.Add(count, new KeyValuePair<string, object?>("sinew.shard", shard));

    public void RelayBatchSent(string destination, int size, double seconds)
    {
        var tag = new KeyValuePair<string, object?>("messaging.destination.name", destination);
        _relayBatchSize.Record(size, tag);
        _relaySendDuration.Record(seconds, tag);
    }

    public void RelayLatency(string destination, double seconds) =>
        _relayLatency.Record(seconds, new KeyValuePair<string, object?>("messaging.destination.name", destination));

    public void ConsumerDuration(string consumer, string outcome, double seconds) =>
        _consumerDuration.Record(seconds, new KeyValuePair<string, object?>("sinew.consumer", consumer), new KeyValuePair<string, object?>("sinew.outcome", outcome));

    public bool RelayLatencyEnabled => _relayLatency.Enabled;

    public void SagaStarted(string saga) => _sagaStarted.Add(1, SagaTag(saga));

    public void SagaCompleted(string saga) => _sagaCompleted.Add(1, SagaTag(saga));

    public void SagaTimeout(string saga) => _sagaTimeouts.Add(1, SagaTag(saga));

    public void SagaStaleTimeout(string saga) => _sagaStaleTimeouts.Add(1, SagaTag(saga));

    public void SagaConflict(string saga) => _sagaConflicts.Add(1, SagaTag(saga));

    public void SagaLate(string saga) => _sagaLate.Add(1, SagaTag(saga));

    public void SagaNotFound(string saga, string result) =>
        _sagaNotFound.Add(1, SagaTag(saga), new KeyValuePair<string, object?>("result", result));

    private static KeyValuePair<string, object?> SagaTag(string saga) => new("sinew.saga", saga);
}
