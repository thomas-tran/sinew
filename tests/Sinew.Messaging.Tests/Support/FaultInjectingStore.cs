using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests;

/// <summary>The store calls a <see cref="FaultInjectingStore"/> can fail.</summary>
internal enum StoreOperation
{
    BeginTransaction,
    Stage,
    RecordInbox,
    Commit,
    Claim,
    MarkSent,
    Release,
    AddQuarantine,
}

/// <summary>
/// A store that fails a named call a set number of times and then behaves normally, which is what a database does across a short
/// outage: the call throws, work done before it in the same transaction is lost, and the next attempt succeeds.
/// It complements <see cref="CrashingStore"/> (one scripted crash) and <see cref="KillableStore"/> (a dead process): this one models an
/// outage the process survives. Every call is counted so a test can say how often the framework retried.
/// </summary>
internal sealed class FaultInjectingStore : IMessageStore
{
    private readonly IMessageStore _inner;
    private readonly object _gate = new();
    private readonly Dictionary<StoreOperation, (int Remaining, Func<Exception> Make)> _plans = [];
    private readonly Dictionary<StoreOperation, int> _calls = [];

    public FaultInjectingStore(IMessageStore inner) => _inner = inner;

    public ILeaseStore Leases => _inner.Leases;

    /// <summary>Makes the next <paramref name="times"/> calls of <paramref name="operation"/> throw. Defaults to an <see cref="System.IO.IOException"/>, as a dropped connection surfaces.</summary>
    public void FailNext(StoreOperation operation, int times = 1, Func<Exception>? failure = null)
    {
        lock (_gate)
        {
            _plans[operation] = (times, failure ?? (() => new System.IO.IOException("simulated store outage")));
        }
    }

    /// <summary>How many times <paramref name="operation"/> was called, including the calls that were made to fail.</summary>
    public int Calls(StoreOperation operation)
    {
        lock (_gate)
        {
            return _calls.GetValueOrDefault(operation);
        }
    }

    internal void Hit(StoreOperation operation)
    {
        Func<Exception>? make = null;
        lock (_gate)
        {
            _calls[operation] = _calls.GetValueOrDefault(operation) + 1;
            if (_plans.TryGetValue(operation, out var plan) && plan.Remaining > 0)
            {
                _plans[operation] = (plan.Remaining - 1, plan.Make);
                make = plan.Make;
            }
        }

        if (make is not null)
        {
            throw make();
        }
    }

    public async ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct)
    {
        Hit(StoreOperation.BeginTransaction);
        return new FaultInjectingTransaction(await _inner.BeginTransactionAsync(ct), this);
    }

    public ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct)
    {
        Hit(StoreOperation.Claim);
        return _inner.ClaimOutboxAsync(claim, ct);
    }

    public ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct)
    {
        Hit(StoreOperation.MarkSent);
        return _inner.MarkSentAsync(messageIds, fence, ct);
    }

    public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct)
    {
        Hit(StoreOperation.Release);
        return _inner.ReleaseOutboxAsync(messageIds, fence, failure, ct);
    }

    public ValueTask<int> MarkSentAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, CancellationToken ct)
    {
        Hit(StoreOperation.MarkSent);
        return _inner.MarkSentAsync(rows, fence, ct);
    }

    public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, string failure, CancellationToken ct)
    {
        Hit(StoreOperation.Release);
        return _inner.ReleaseOutboxAsync(rows, fence, failure, ct);
    }

    public ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct) => _inner.PurgeSagasAsync(maxRecords, ct);
}

/// <summary>Forwards to a real transaction and fails the calls its store was told to fail. A failed commit leaves the real transaction uncommitted, so its work is rolled back on dispose.</summary>
internal sealed class FaultInjectingTransaction(IStoreTransaction inner, FaultInjectingStore owner) : IStoreTransaction, IQuarantineTransaction, IRecurringTransaction, IReceiptTransaction
{
    public ValueTask StageAsync(OutboxMessage message, CancellationToken ct)
    {
        owner.Hit(StoreOperation.Stage);
        return inner.StageAsync(message, ct);
    }

    public ValueTask<bool> CancelStagedAsync(string messageId, string? tenant, CancellationToken ct) => inner.CancelStagedAsync(messageId, tenant, ct);

    public ValueTask<InboxOutcome> RecordInboxAsync(InboxEntry entry, CancellationToken ct)
    {
        owner.Hit(StoreOperation.RecordInbox);
        return inner.RecordInboxAsync(entry, ct);
    }

    public ValueTask<SagaRecord?> LoadSagaAsync(SagaKey key, CancellationToken ct) => inner.LoadSagaAsync(key, ct);

    public ValueTask InsertSagaAsync(SagaRecord record, CancellationToken ct) => inner.InsertSagaAsync(record, ct);

    public ValueTask UpdateSagaAsync(SagaRecord record, int expectedVersion, CancellationToken ct) => inner.UpdateSagaAsync(record, expectedVersion, ct);

    public ValueTask CommitAsync(CancellationToken ct)
    {
        owner.Hit(StoreOperation.Commit);
        return inner.CommitAsync(ct);
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    public ValueTask<bool> AddQuarantineAsync(QuarantineEntry entry, CancellationToken ct)
    {
        owner.Hit(StoreOperation.AddQuarantine);
        return ((IQuarantineTransaction)inner).AddQuarantineAsync(entry, ct);
    }

    public ValueTask<IReadOnlyList<QuarantineRecord>> ListQuarantineAsync(QuarantineQuery query, CancellationToken ct) =>
        ((IQuarantineTransaction)inner).ListQuarantineAsync(query, ct);

    public ValueTask<QuarantineRecord?> GetQuarantineAsync(string quarantineId, CancellationToken ct) =>
        ((IQuarantineTransaction)inner).GetQuarantineAsync(quarantineId, ct);

    public ValueTask<bool> ResolveQuarantineAsync(string quarantineId, QuarantineStatus status, string resolvedBy, string? note, CancellationToken ct) =>
        ((IQuarantineTransaction)inner).ResolveQuarantineAsync(quarantineId, status, resolvedBy, note, ct);

    public ValueTask<RecurringRecord> SyncRecurringAsync(string name, string schedule, DateTimeOffset firstDue, CancellationToken ct) =>
        ((IRecurringTransaction)inner).SyncRecurringAsync(name, schedule, firstDue, ct);

    public ValueTask<IReadOnlyList<RecurringRecord>> ListDueRecurringAsync(int maxRecords, CancellationToken ct) =>
        ((IRecurringTransaction)inner).ListDueRecurringAsync(maxRecords, ct);

    public ValueTask<bool> AdvanceRecurringAsync(string name, int expectedVersion, DateTimeOffset nextDue, DateTimeOffset firedDue, CancellationToken ct) =>
        ((IRecurringTransaction)inner).AdvanceRecurringAsync(name, expectedVersion, nextDue, firedDue, ct);

    public ValueTask<ReceiptClaim> ClaimReceiptAsync(ReceiptKey key, byte[] requestHash, TimeSpan retention, CancellationToken ct) =>
        ((IReceiptTransaction)inner).ClaimReceiptAsync(key, requestHash, retention, ct);

    public ValueTask CompleteReceiptAsync(ReceiptKey key, byte[] result, CancellationToken ct) =>
        ((IReceiptTransaction)inner).CompleteReceiptAsync(key, result, ct);

    public ValueTask<int> PurgeReceiptsAsync(int maxRecords, CancellationToken ct) =>
        ((IReceiptTransaction)inner).PurgeReceiptsAsync(maxRecords, ct);
}
