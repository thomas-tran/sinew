using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;

namespace Sinew.Messaging;

/// <summary>The counters of the messaging core, on the <c>Sinew</c> meter. Instruments cost nothing without a listener.</summary>
internal sealed class MessagingTelemetry
{
    public const string MeterName = "Sinew";

    // Without a meter factory every instance would otherwise create a meter that nothing disposes.
    private static readonly Meter FallbackMeter = new(MeterName);

    private readonly Meter _meter;
    private readonly Counter<long> _staged;
    private readonly Counter<long> _scheduled;
    private readonly Counter<long> _scheduleCancelled;
    private readonly Counter<long> _recurringRuns;
    private readonly Counter<long> _idempotency;
    private readonly Counter<long> _relaySent;
    private readonly Counter<long> _directPublish;
    private readonly Counter<long> _claimChecks;
    private readonly Counter<long> _leaseLost;
    private readonly Counter<long> _shardFailures;
    private readonly Counter<long> _rowsQuarantined;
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
    private readonly Counter<long> _retentionDeleted;
    private readonly Counter<long> _receiverRestarts;
    private readonly Counter<long> _receiverPauses;
    private readonly UpDownCounter<long> _consumerInFlight;
    private readonly Counter<long> _retentionFailures;
    private readonly Histogram<long> _relayBatchSize;
    private readonly Histogram<double> _relaySendDuration;
    private readonly Histogram<double> _relayLatency;
    private readonly Histogram<double> _consumerDuration;
    private readonly Counter<long> _orderedRetries;
    private readonly Counter<long> _orderedInterrupted;
    private readonly Histogram<double> _orderedWait;
    private readonly Counter<long> _batchIsolations;
    private readonly Histogram<long> _batchSize;
    private readonly Histogram<double> _batchWait;
    private readonly Histogram<double> _batchDuration;

    public MessagingTelemetry(IMeterFactory? meterFactory)
    {
        var meter = _meter = meterFactory?.Create(MeterName) ?? FallbackMeter;
        _staged = meter.CreateCounter<long>("sinew.outbox.publish", "{message}", "Integration events PublishAsync staged, per staging mode. Counted at staging: a transaction that later rolls back still counted its events.");
        _scheduled = meter.CreateCounter<long>("sinew.schedule.scheduled", "{message}", "Messages scheduled, per staging mode. Counted at staging, like sinew.outbox.publish.");
        _scheduleCancelled = meter.CreateCounter<long>("sinew.schedule.cancelled", "{message}", "Cancel calls, per result: cancelled, or not-cancellable (unknown, already cancelled or already claimed).");
        _recurringRuns = meter.CreateCounter<long>("sinew.recurring.runs", "{run}", "Recurring occurrences handled, per outcome: run (on time), missed (late catch-up staged), skipped (late, not staged), failed (staging threw; retried next tick).");
        _idempotency = meter.CreateCounter<long>("sinew.idempotency.requests", "{request}", "Keyed requests handled by the idempotent executor, per outcome: executed, replayed, mismatch, in-progress, declined.");
        _directPublish = meter.CreateCounter<long>("sinew.direct.publish", "{message}", "Messages sent by a direct publish (no outbox), per destination and outcome: sent (the broker accepted) or failed (the send threw). A cancelled call is not counted: the outcome is unknown.");
        _claimChecks = meter.CreateCounter<long>("sinew.claimcheck.payloads", "{payload}", "Payloads moved through the claim-check store, per operation (store, restore) and outcome: success, failed (the store threw; the message is retried) or refused (restore only: the reference or the stored bytes are not usable).");
        _relaySent = meter.CreateCounter<long>("sinew.relay.sent", "{message}", "Messages the broker accepted from the relay.");
        _leaseLost = meter.CreateCounter<long>("sinew.relay.lease.lost", "{lease}", "Relay leases lost or fenced.");
        _shardFailures = meter.CreateCounter<long>("sinew.relay.shard.failures", "{failure}", "Relay attempts on a shard that found a claimed row it could not prepare for sending (for example an unreadable envelope). The shard is blocked and backs off; other shards continue.");
        _rowsQuarantined = meter.CreateCounter<long>("sinew.relay.rows.quarantined", "{row}", "Damaged outbox rows the relay moved to the quarantine, per shard. Always 0 unless RelayOptions.UnreadableRows is Quarantine. Each one is a message that was not sent.");
        _duplicates = meter.CreateCounter<long>("sinew.duplicates", "{message}", "Duplicates detected, per idempotency layer.");
        _consumerHandled = meter.CreateCounter<long>("sinew.consumer.handled", "{message}", "Messages settled by a consumer, per outcome.");
        _hookFailures = meter.CreateCounter<long>("sinew.consumer.hook.failures", "{failure}", "Consumer lifecycle hooks that threw, per hook: on-succeeded (the message is then not completed) or on-failed (the consumer's decision stands).");
        _quarantineAdded = meter.CreateCounter<long>("sinew.quarantine.added", "{message}", "Rejected messages and parked outbox rows written to the quarantine, per reason code. A redelivery of a message already quarantined is not counted.");
        _quarantineResolved = meter.CreateCounter<long>("sinew.quarantine.resolved", "{message}", "Quarantined messages an operator resolved, per resolution: replayed (handled), released (an outbox row put back in the outbox) or discarded.");
        _sagaStarted = meter.CreateCounter<long>("sinew.saga.started", "{saga}", "Saga instances started.");
        _sagaCompleted = meter.CreateCounter<long>("sinew.saga.completed", "{saga}", "Saga instances completed.");
        _sagaTimeouts = meter.CreateCounter<long>("sinew.saga.timeouts", "{saga}", "Valid saga timeouts fired.");
        _sagaStaleTimeouts = meter.CreateCounter<long>("sinew.saga.timeout.stale", "{timeout}", "Timeout messages discarded as stale.");
        _sagaConflicts = meter.CreateCounter<long>("sinew.saga.conflicts", "{conflict}", "Optimistic-concurrency conflicts, retried.");
        _sagaLate = meter.CreateCounter<long>("sinew.saga.late_messages", "{message}", "Messages handled on a completed saga's tombstone.");
        _sagaNotFound = meter.CreateCounter<long>("sinew.saga.not_found", "{message}", "Messages that found no saga instance, per result.");
        _relayResent = meter.CreateCounter<long>("sinew.relay.resent", "{message}", "Rows sent after at least one earlier attempt failed. A send whose acknowledgement was lost to a crash is not counted: the store does not record it.");
        _retentionDeleted = meter.CreateCounter<long>("sinew.retention.deleted", "{row}", "Rows the retention loop deleted, per kind: outbox (sent rows), inbox, quarantine (resolved records) or receipt (expired).");
        _retentionFailures = meter.CreateCounter<long>("sinew.retention.failures", "{failure}", "Retention runs of one kind that threw (store outage, deadlock). The next interval tries again.");
        _receiverRestarts = meter.CreateCounter<long>("sinew.receiver.restarts", "{restart}", "Receivers the consumer host replaced after their delivery loop died, per consumer. A restart that itself failed is counted once, when the receiver is running again.");
        _receiverPauses = meter.CreateCounter<long>("sinew.receiver.pauses", "{pause}", "Times the circuit breaker of a subscription stopped its receiver because deliveries kept failing, per consumer.");
        _consumerInFlight = meter.CreateUpDownCounter<long>("sinew.consumer.in_flight", "{message}", "Deliveries a consumer is handling right now, from the envelope check to the settlement decision.");
        _relayBatchSize = meter.CreateHistogram<long>("sinew.relay.batch.size", "{message}", "Messages in a batch sent to the broker.");
        _relaySendDuration = meter.CreateHistogram<double>("sinew.relay.send.duration", "s", "Time the broker took to accept a batch.");
        _relayLatency = meter.CreateHistogram<double>("sinew.relay.latency", "s", "Time from staging to the broker accepting the message. Measured from the envelope time, which is set at staging, not at commit.");
        _consumerDuration = meter.CreateHistogram<double>("sinew.consumer.duration", "s", "Time a consumer took for a delivery: envelope checks, handler and commit. Recorded for every delivery that was settled.");
        _orderedRetries = meter.CreateCounter<long>("sinew.ordered.retries", "{message}", "Retries of a message of an ordered subscription that were run in this process while the message kept its ordering key, instead of going back to the broker.");
        _orderedInterrupted = meter.CreateCounter<long>("sinew.ordered.interrupted", "{message}", "Messages of an ordered subscription that were sent back to the broker unhandled because the message ahead of them in the same ordering key failed to settle.");
        _orderedWait = meter.CreateHistogram<double>("sinew.ordered.wait", "s", "Time a message of an ordered subscription waited for the messages ahead of it in the same ordering key. Recorded only for messages that had to wait.");
        _batchIsolations = meter.CreateCounter<long>("sinew.batch.isolations", "{batch}", "Batches whose handler failed and whose messages were then run one at a time to find the one that failed.");
        _batchSize = meter.CreateHistogram<long>("sinew.batch.size", "{message}", "Messages in a batch handed to a batch handler, per consumer and what closed the batch: size (the limit was reached) or time (the wait ran out).");
        _batchWait = meter.CreateHistogram<double>("sinew.batch.wait", "s", "Time from the first message of a batch arriving to the batch being handed to the handler: the latency the batch adds to its first message.");
        _batchDuration = meter.CreateHistogram<double>("sinew.batch.duration", "s", "Time a batch handler and its commit took, per consumer and outcome: committed or failed. Recorded once per run of the handler, so an isolated batch records the failed run and each single-message run.");
    }

    /// <summary>
    /// Publishes what a relay reports about itself as observable gauges: they are read by the collector, so they cost nothing between
    /// collections. Called by each relay once; the gauges of two relays in one process add up in the backend.
    /// </summary>
    public void ObserveRelay(Func<RelayStatus> status)
    {
        _meter.CreateObservableGauge("sinew.relay.leases.held", () => (long)status().LeasesHeld, "{lease}", "Outbox shard leases this relay holds. 0 on a standby instance, and before the first cycle.");
        _meter.CreateObservableGauge("sinew.relay.shards.backing_off", () => (long)status().ShardsBackingOff, "{shard}", "Shards this relay skips until a backoff passes after a failed send.");
        _meter.CreateObservableGauge("sinew.relay.shards.failing", () => (long)status().ShardsFailing, "{shard}", "Shards whose last attempt found a row the relay could not prepare for sending. Above 0 means a blocked shard that needs an operator.");
        _meter.CreateObservableGauge(
            "sinew.relay.cycle.age",
            () =>
            {
                var current = status();
                return current.LastCycleCompletedAt is { } last
                    ? [new Measurement<double>((current.Now - last).TotalSeconds)]
                    : Array.Empty<Measurement<double>>();
            },
            "s",
            "Seconds since the relay last completed a cycle. A value above the lease lifetime means a stalled relay. No value before the first cycle.");
    }

    /// <summary>Publishes the last measured difference between the host clock and the database clock.</summary>
    public void ObserveClockSkew(Func<double?> skew) =>
        _meter.CreateObservableGauge(
            "sinew.clock.skew",
            () => skew() is { } seconds ? [new Measurement<double>(seconds)] : Array.Empty<Measurement<double>>(),
            "s",
            "Host time minus database time, as last measured. Positive when this host is ahead. Reported only for stores that implement IStoreClock.");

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

    public void DirectPublished(string destination, string outcome) =>
        _directPublish.Add(1, new KeyValuePair<string, object?>("messaging.destination.name", destination), new KeyValuePair<string, object?>("sinew.outcome", outcome));

    public void ClaimCheck(string operation, string outcome) =>
        _claimChecks.Add(1, new KeyValuePair<string, object?>("sinew.operation", operation), new KeyValuePair<string, object?>("sinew.outcome", outcome));

    public void RelaySent(long count, int shard) =>
        _relaySent.Add(count, new KeyValuePair<string, object?>("sinew.shard", shard));

    public void ShardFailed(int shard) =>
        _shardFailures.Add(1, new KeyValuePair<string, object?>("sinew.shard", shard));

    public void RowQuarantined(int shard)
    {
        _rowsQuarantined.Add(1, new KeyValuePair<string, object?>("sinew.shard", shard));
        QuarantineAdded(RejectReason.UnreadableOutboxRow);
    }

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

    public void RetentionDeleted(string kind, long rows) =>
        _retentionDeleted.Add(rows, new KeyValuePair<string, object?>("sinew.kind", kind));

    public void ConsumerInFlight(string consumer, int delta) =>
        _consumerInFlight.Add(delta, new KeyValuePair<string, object?>("sinew.consumer", consumer));

    /// <summary>Publishes the last sampled outbox backlog. No value is reported before the first sample.</summary>
    public void ObserveOutboxBacklog(Func<OutboxBacklogSample?> sample)
    {
        _meter.CreateObservableGauge(
            "sinew.outbox.backlog",
            () => sample() is { } s ? [new Measurement<long>(s.Pending)] : Array.Empty<Measurement<long>>(),
            "{message}",
            "Outbox rows due and not yet sent, as of the last sample. Rows scheduled for later are not counted. Every instance that samples reports the same number: take the max, not the sum.");
        _meter.CreateObservableGauge(
            "sinew.outbox.oldest_age",
            () => sample() is { } s ? [new Measurement<double>(s.OldestAgeSeconds)] : Array.Empty<Measurement<double>>(),
            "s",
            "Seconds the oldest due, unsent outbox row has been waiting past its due time, as of the last sample; 0 when none waits.");
    }

    /// <summary>Publishes the last sampled backlog of each consumer whose transport can report it.</summary>
    public void ObserveConsumerBacklog(Func<IReadOnlyList<KeyValuePair<string, long>>> sample) =>
        _meter.CreateObservableGauge(
            "sinew.consumer.backlog",
            () => sample().Select(c => new Measurement<long>(c.Value, new KeyValuePair<string, object?>("sinew.consumer", c.Key))).ToArray(),
            "{message}",
            "Messages waiting in the source of a consumer, as of the last sample. Approximate: the broker counts, with delay. Reported only for transports that implement IBacklogReportingReceiver.");

    public void ReceiverPaused(string consumer) =>
        _receiverPauses.Add(1, new KeyValuePair<string, object?>("sinew.consumer", consumer));

    public void ReceiverRestarted(string consumer) =>
        _receiverRestarts.Add(1, new KeyValuePair<string, object?>("sinew.consumer", consumer));

    /// <summary>Publishes whether each receiver of this host is running, as a gauge read by the collector.</summary>
    public void ObserveReceivers(Func<IReadOnlyList<ReceiverStatus>> status) =>
        _meter.CreateObservableGauge(
            "sinew.receiver.running",
            () =>
            {
                var statuses = status();
                var measurements = new Measurement<long>[statuses.Count];
                for (var i = 0; i < measurements.Length; i++)
                {
                    measurements[i] = new Measurement<long>(statuses[i].State == ReceiverState.Running ? 1 : 0, new KeyValuePair<string, object?>("sinew.consumer", statuses[i].Consumer));
                }

                return measurements;
            },
            "{receiver}",
            "1 while the receiver of a consumer is delivering, 0 while it is starting, being replaced after a fault, paused by its circuit breaker, or stopped.");

    public void RetentionFailed(string kind) =>
        _retentionFailures.Add(1, new KeyValuePair<string, object?>("sinew.kind", kind));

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

    public void OrderedRetried(string consumer) =>
        _orderedRetries.Add(1, new KeyValuePair<string, object?>("sinew.consumer", consumer));

    public void OrderedInterrupted(string consumer) =>
        _orderedInterrupted.Add(1, new KeyValuePair<string, object?>("sinew.consumer", consumer));

    public void OrderedWaited(string consumer, double seconds) =>
        _orderedWait.Record(seconds, new KeyValuePair<string, object?>("sinew.consumer", consumer));

    public void BatchIsolated(string consumer) =>
        _batchIsolations.Add(1, new KeyValuePair<string, object?>("sinew.consumer", consumer));

    public void BatchClosed(string consumer, string trigger, int size, double waitSeconds)
    {
        var consumerTag = new KeyValuePair<string, object?>("sinew.consumer", consumer);
        _batchSize.Record(size, consumerTag, new KeyValuePair<string, object?>("sinew.trigger", trigger));
        _batchWait.Record(waitSeconds, consumerTag);
    }

    public void BatchDuration(string consumer, string outcome, double seconds) =>
        _batchDuration.Record(seconds, new KeyValuePair<string, object?>("sinew.consumer", consumer), new KeyValuePair<string, object?>("sinew.outcome", outcome));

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
