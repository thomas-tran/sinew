using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

// Batch handling lives in its own file so the one-message path in MessageConsumer.cs stays readable. It reuses that path's settlement
// helpers (RefuseAsync, FailAsync, the hooks), so a message in a batch is refused, retried, rejected and quarantined by the same code.
public sealed partial class MessageConsumer
{
    private readonly Dictionary<Type, BatchHandlerRegistration> _batchHandlers = [];

    /// <summary>
    /// Registers the batch handler of a message type. A batch of messages of this type is handled by one call in one store transaction,
    /// see <see cref="OnBatchAsync"/>. A type has either a per-message handler or a batch handler, not both. Register every handler
    /// before the receiver starts.
    /// </summary>
    /// <typeparam name="T">The message type; it must be registered in the contract registry.</typeparam>
    /// <param name="handler">
    /// The handler. An exception rolls back everything it wrote for the whole batch; <see cref="MessageConsumerOptions.IsolateBatchFailures"/>
    /// decides what happens to the messages. It can run again for a subset of the batch, so side effects outside the transaction must be idempotent.
    /// </param>
    /// <returns>This consumer.</returns>
    /// <exception cref="InvalidOperationException">The type already has a handler.</exception>
    public MessageConsumer HandleBatch<T>(Func<MessageBatch<T>, CancellationToken, ValueTask> handler)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (_handlers.ContainsKey(typeof(T)))
        {
            throw new InvalidOperationException($"{typeof(T).FullName} already has a per-message handler in consumer '{_options.Name}'. A type has one handler: per message or per batch.");
        }

        var consumer = _options.Name;
        var registration = new BatchHandlerRegistration((entries, transaction, ct) =>
        {
            var items = new BatchItem<T>[entries.Count];
            for (var i = 0; i < items.Length; i++)
            {
                items[i] = new BatchItem<T>((T)entries[i].Message, entries[i].Context!);
            }

            return handler(new MessageBatch<T>(items, transaction, consumer), ct);
        });
        if (!_batchHandlers.TryAdd(typeof(T), registration))
        {
            throw new InvalidOperationException($"{typeof(T).FullName} already has a batch handler in consumer '{_options.Name}'.");
        }

        return this;
    }

    /// <summary>
    /// Handles messages as batches and returns one settlement decision per message, in the order of <paramref name="envelopes"/>.
    /// Each message is validated and decoded alone; one that is refused (bad envelope, unknown contract, no batch handler for its type)
    /// is rejected without affecting the others. The rest are grouped by type, in arrival order, and each group is one unit of work: one
    /// store transaction holds the inbox record of every message (taken in message-ID order, so two batches that share messages cannot
    /// wait on each other), the handler's writes and the messages it stages, and it commits once. Messages the inbox already holds are
    /// completed without reaching the handler. After the commit <see cref="MessageConsumerOptions.OnSucceeded"/> runs for each message, and a
    /// hook that throws sends only that message to the failure policy.
    /// </summary>
    /// <remarks>
    /// If the handler or the commit throws, nothing was committed. With <see cref="MessageConsumerOptions.IsolateBatchFailures"/> (the
    /// default) and more than one message, each message is then handled alone in its own transaction, so the one that fails goes to
    /// the failure policy and the rest complete. Without it every message of the batch goes to the policy with the same exception.
    /// Cancellation is never a failure: it is thrown to the caller with nothing committed.
    /// </remarks>
    /// <param name="envelopes">The messages. The transport settles each one with the decision at the same index.</param>
    /// <param name="ct">Cancelled when the receiver stops.</param>
    /// <returns>One decision per message.</returns>
    public async ValueTask<IReadOnlyList<SettlementDecision>> OnBatchAsync(IReadOnlyList<IncomingEnvelope> envelopes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelopes);
        var decisions = new SettlementDecision[envelopes.Count];
        if (decisions.Length == 0)
        {
            return decisions;
        }

        var started = _time.GetTimestamp();
        var readable = new List<BatchEntry>(decisions.Length);
        var restored = await RestorePayloadsAsync(envelopes, started, ct).ConfigureAwait(false);
        for (var i = 0; i < decisions.Length; i++)
        {
            var (envelope, settled) = restored[i];
            if (settled is { } decision)
            {
                decisions[i] = decision;
            }
            else if (_options.WireProfile.TryReadChecked(envelope, out var received, out var error))
            {
                readable.Add(new BatchEntry(i, envelope, received.Header, received.Payload));
            }
            else
            {
                decisions[i] = await RefuseAsync(envelope, null, ConsumerStage.Validation, RejectReason.InvalidEnvelope, error, null, started, null, ct).ConfigureAwait(false);
            }
        }

        // One span for the batch, linked to every message's span. Per-message settlement is visible in the metrics, not as spans.
        using var activity = readable.Count == 0
            ? null
            : MessagingActivities.StartProcessBatch(_options.Name, readable[0].Header.Contract.Name, readable.Count, readable.Select(e => (e.Envelope.Headers, e.Header)).ToArray());
        var groups = new List<(BatchHandlerRegistration Handler, List<BatchEntry> Entries)>();
        foreach (var entry in readable)
        {
            var decoded = await _serializer.DeserializeAsync(entry.Header, entry.Wire, ct).ConfigureAwait(false);
            if (!decoded.IsSuccess)
            {
                decisions[entry.Index] = await RefuseAsync(entry.Envelope, entry.Header, ConsumerStage.Validation, decoded.Reason, decoded.Detail ?? decoded.Reason, null, started, null, ct).ConfigureAwait(false);
                continue;
            }

            entry.Message = decoded.Message;
            if (!_batchHandlers.TryGetValue(decoded.Message.GetType(), out var handler))
            {
                decisions[entry.Index] = await RefuseAsync(entry.Envelope, entry.Header, ConsumerStage.Validation, RejectReason.NoHandler, $"Consumer '{_options.Name}' has no batch handler for {decoded.Message.GetType().Name}.", null, started, null, ct).ConfigureAwait(false);
                continue;
            }

            var group = groups.Find(g => ReferenceEquals(g.Handler, handler));
            if (group.Entries is null)
            {
                group = (handler, []);
                groups.Add(group);
            }

            group.Entries.Add(entry);
        }

        foreach (var (handler, entries) in groups)
        {
            await RunGroupAsync(entries, handler, decisions, started, activity, _options.IsolateBatchFailures, null, ct).ConfigureAwait(false);
        }

        return decisions;
    }

    private async ValueTask<(IncomingEnvelope Envelope, SettlementDecision? Settled)[]> RestorePayloadsAsync(IReadOnlyList<IncomingEnvelope> envelopes, long started, CancellationToken ct)
    {
        var restored = envelopes.Select(e => (Envelope: e, Settled: (SettlementDecision?)null)).ToArray();
        var referenced = Enumerable.Range(0, restored.Length).Where(i => ClaimCheck.IsReferenced(restored[i].Envelope)).ToArray();
        if (referenced.Length > 0)
        {
            await Parallel.ForEachAsync(
                referenced,
                new ParallelOptions { MaxDegreeOfParallelism = ClaimCheck.MaxParallelCalls, CancellationToken = ct },
                async (i, token) => restored[i] = await RestorePayloadAsync(restored[i].Envelope, started, token).ConfigureAwait(false)).ConfigureAwait(false);
        }

        return restored;
    }

    // A batch handler is the only handler of its type, so one message for it runs as a batch of one. That keeps quarantine replay and any
    // caller of OnMessageAsync working for a batch subscription without a second code path.
    private async ValueTask<SettlementDecision> RunAsBatchOfOneAsync(
        IncomingEnvelope envelope, EnvelopeHeader header, object message, BatchHandlerRegistration handler, ReplayClaim? claim, long started, Activity? activity, CancellationToken ct)
    {
        var decisions = new SettlementDecision[1];
        var entry = new BatchEntry(0, envelope, header, default) { Message = message };
        await RunGroupAsync([entry], handler, decisions, started, activity, isolate: false, claim, ct).ConfigureAwait(false);

        // The group code tags nothing per message; the one-message span carries the outcome like the per-message path does.
        activity?.SetTag("sinew.outcome", decisions[0].Kind switch
        {
            SettlementKind.Complete => entry.Outcome == HandlerOutcome.Duplicate ? "duplicate" : "success",
            SettlementKind.RetryLater => "retry",
            _ => "rejected",
        });
        return decisions[0];
    }

    private async ValueTask RunGroupAsync(
        List<BatchEntry> group, BatchHandlerRegistration handler, SettlementDecision[] decisions, long started, Activity? activity, bool isolate, ReplayClaim? claim, CancellationToken ct)
    {
        var attempt = _time.GetTimestamp();
        try
        {
            await ExecuteGroupAsync(group, handler, claim, ct).ConfigureAwait(false);
            _telemetry.BatchDuration(_options.Name, "committed", _time.GetElapsedTime(attempt).TotalSeconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The receiver is stopping. Nothing was committed, so the broker redelivers every message.
            activity?.SetTag("sinew.outcome", "cancelled");
            throw;
        }
        catch (ReplayClaimLostException)
        {
            activity?.SetTag("sinew.outcome", "not-active");
            throw;
        }
#pragma warning disable CA1031 // Any handler or store failure goes to the failure policy; the exception is logged, never swallowed silently.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _telemetry.BatchDuration(_options.Name, "failed", _time.GetElapsedTime(attempt).TotalSeconds);
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            activity?.AddException(ex);
            if (isolate && group.Count > 1)
            {
                _telemetry.BatchIsolated(_options.Name);
                activity?.SetTag("sinew.batch.isolated", true);
                foreach (var entry in group)
                {
                    await RunGroupAsync([entry], handler, decisions, started, activity, isolate: false, null, ct).ConfigureAwait(false);
                }

                return;
            }

            await SettleFailedGroupAsync(group, ex, decisions, started, ct).ConfigureAwait(false);
            return;
        }

        foreach (var entry in group)
        {
            decisions[entry.Index] = await ConcludeCommittedAsync(entry, started, ct).ConfigureAwait(false);
        }
    }

    // Everything the handler writes, and every inbox record, is in one transaction that commits once or not at all.
    private async ValueTask ExecuteGroupAsync(List<BatchEntry> group, BatchHandlerRegistration handler, ReplayClaim? claim, CancellationToken ct)
    {
        if (_store is null)
        {
            // Store-less: no transaction and no dedupe record. The handler runs on every delivery.
            foreach (var entry in group)
            {
                entry.Context = new ConsumeContext(_stager, null, entry.Header, _options.Name, entry.Envelope.DeliveryCount);
                entry.Outcome = HandlerOutcome.Handled;
            }

            await handler.Run(group, null, ct).ConfigureAwait(false);
            return;
        }

        var transaction = await _store.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var _ = transaction.ConfigureAwait(false);
        if (claim is not null)
        {
            await claim.TakeAsync(transaction, ct).ConfigureAwait(false);
        }

        // A fixed lock order: two consumers that hold overlapping messages and recorded them in arrival order could each wait on the
        // inbox row the other already holds. Ordinal order is the same everywhere.
        foreach (var entry in group.OrderBy(e => e.Header.Id, StringComparer.Ordinal))
        {
            var hash = PayloadHash.Compute(entry.Envelope.Payload.Span);
            entry.Outcome = await _options.Dedupe.BeginAsync(transaction, _options.Name, entry.Header, hash, ct).ConfigureAwait(false) switch
            {
                DedupeDecision.Duplicate => HandlerOutcome.Duplicate,
                DedupeDecision.IdConflict => HandlerOutcome.IdConflict,
                _ => HandlerOutcome.Handled,
            };
        }

        var live = group.Where(e => e.Outcome == HandlerOutcome.Handled).ToList();
        if (live.Count == 0)
        {
            if (group.All(e => e.Outcome == HandlerOutcome.Duplicate))
            {
                await CommitClaimOnlyAsync(transaction, claim, ct).ConfigureAwait(false);
            }

            return;
        }

        foreach (var entry in live)
        {
            entry.Context = new ConsumeContext(_stager, transaction, entry.Header, _options.Name, entry.Envelope.DeliveryCount);
        }

        await handler.Run(live, transaction, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        claim?.Committed();
    }

    // The group was rolled back as a whole and is not isolated. A message the inbox called a duplicate or an ID conflict was settled by
    // earlier committed work and is concluded as such: failing it would count a retry against a message that was already handled.
    private async ValueTask SettleFailedGroupAsync(List<BatchEntry> group, Exception ex, SettlementDecision[] decisions, long started, CancellationToken ct)
    {
        foreach (var entry in group)
        {
            if (entry.Outcome is HandlerOutcome.Duplicate or HandlerOutcome.IdConflict)
            {
                decisions[entry.Index] = await ConcludeCommittedAsync(entry, started, ct).ConfigureAwait(false);
            }
            else if (ex is RejectMessageException reject && group.Count == 1)
            {
                decisions[entry.Index] = await RefuseAsync(entry.Envelope, entry.Header, ConsumerStage.Handler, reject.Reason, reject.Message, reject, started, null, ct).ConfigureAwait(false);
            }
            else
            {
                decisions[entry.Index] = await FailAsync(entry.Envelope, entry.Header, ConsumerStage.Handler, ex, started, null, ct).ConfigureAwait(false);
            }
        }
    }

    // What happens to one message after its group committed: refuse an ID conflict, run the hook, complete.
    private async ValueTask<SettlementDecision> ConcludeCommittedAsync(BatchEntry entry, long started, CancellationToken ct)
    {
        if (entry.Outcome == HandlerOutcome.IdConflict)
        {
            return await RefuseAsync(entry.Envelope, entry.Header, ConsumerStage.Validation, RejectReason.IdConflict, $"Message {entry.Header.Id} was seen before with a different payload.", null, started, null, ct).ConfigureAwait(false);
        }

        var duplicate = entry.Outcome == HandlerOutcome.Duplicate;
        if (duplicate)
        {
            _telemetry.Duplicate("consumer", _options.Name);
        }

        var stage = ConsumerStage.Handler;
        try
        {
            if (_options.OnSucceeded is { } hook)
            {
                stage = ConsumerStage.OnSucceeded;
                await RunSucceededHookAsync(hook, entry.Envelope, entry.Header, duplicate, ct).ConfigureAwait(false);
            }

            Conclude(duplicate ? "duplicate" : "success", started, null);
            return SettlementDecision.Complete;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (RejectMessageException ex)
        {
            return await RefuseAsync(entry.Envelope, entry.Header, stage, ex.Reason, ex.Message, ex, started, null, ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A hook failure goes to the failure policy for this message only; the exception is logged, never swallowed silently.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return await FailAsync(entry.Envelope, entry.Header, stage, ex, started, null, ct).ConfigureAwait(false);
        }
    }

    private sealed class BatchHandlerRegistration(Func<IReadOnlyList<BatchEntry>, IStoreTransaction?, CancellationToken, ValueTask> run)
    {
        public ValueTask Run(IReadOnlyList<BatchEntry> entries, IStoreTransaction? transaction, CancellationToken ct) => run(entries, transaction, ct);
    }

    private sealed class BatchEntry(int index, IncomingEnvelope envelope, EnvelopeHeader header, ReadOnlyMemory<byte> wire)
    {
        public int Index { get; } = index;

        public IncomingEnvelope Envelope { get; } = envelope;

        public EnvelopeHeader Header { get; } = header;

        /// <summary>The payload as the wire profile read it, which is what the serializer decodes.</summary>
        public ReadOnlyMemory<byte> Wire { get; } = wire;

        public object Message { get; set; } = null!;

        public ConsumeContext? Context { get; set; }

        /// <summary>Set by the dedupe check; <see langword="null"/> until then.</summary>
        public HandlerOutcome? Outcome { get; set; }
    }
}
