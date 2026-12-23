using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>
/// A message store that keeps everything in memory, for tests and local development. It follows the same contract as the
/// database stores: writes join a transaction and become visible together at commit, a concurrent duplicate inbox record
/// waits for the first transaction to end, and saga writes are checked against the committed version. Nothing survives the
/// process.
/// </summary>
public sealed class InMemoryMessageStore : IMessageStore, ILeaseStore, IRetentionStore, IOutboxBacklogStore, IOutboxQuarantineStore
{
    private readonly TimeProvider _time;

    // Protects every collection below. Transactions buffer their writes and apply them under this lock at commit,
    // so readers never see a half-applied transaction.
    private readonly object _gate = new();
    private readonly List<Row> _outbox = [];
    private readonly Dictionary<InboxKey, StoredInbox> _inbox = [];
    private readonly Dictionary<SagaKey, SagaRecord> _sagas = [];

    // Inbox keys reserved by open transactions. A second transaction that finds a key reserved waits for the first to end,
    // which is what a unique index does in a database.
    private readonly Dictionary<InboxKey, TaskCompletionSource> _openReservations = [];
    private readonly Dictionary<string, LeaseRow> _leases = new(StringComparer.Ordinal);

    // Receipts follow the inbox pattern: a claim reserves the key until its transaction ends, and a second claim waits.
    private readonly Dictionary<ReceiptKey, StoredReceipt> _receipts = [];
    private readonly Dictionary<ReceiptKey, TaskCompletionSource> _openReceiptClaims = [];

    // Recurring schedules by name. A name an open transaction advanced is held until it ends, so two advances of one
    // version cannot both return true.
    private readonly Dictionary<string, RecurringRecord> _recurring = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object> _recurringHeldBy = new(StringComparer.Ordinal);

    // Quarantine records by ID. Active keys and ids resolving in open transactions are held until those end, so two transactions
    // cannot both add the same message or both resolve one record. A database waits on a unique index; this answers false at once.
    private readonly Dictionary<string, QuarantineRecord> _quarantine = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Tenant, string Consumer, string MessageId), object> _quarantineKeysHeldBy = [];
    private readonly Dictionary<string, object> _quarantineResolvingHeldBy = new(StringComparer.Ordinal);
    private long _sequence;

    /// <summary>Creates an empty store.</summary>
    /// <param name="time">The clock for due times, claim expiry and leases.</param>
    public InMemoryMessageStore(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    /// <inheritdoc />
    public ILeaseStore Leases => this;

    /// <inheritdoc />
    public ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return new ValueTask<IStoreTransaction>(new Transaction(this));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            var claimed = _outbox
                .Where(r => r.Status == RowStatus.Ready
                    && r.CancelledBy is null
                    && r.Message.Shard == claim.Shard
                    && r.Message.DueAt <= now
                    && (r.ClaimFence is null || r.ClaimFence < claim.Fence || r.ClaimUntil <= now))
                .OrderBy(r => r.Sequence)
                .Take(claim.BatchSize)
                .ToList();
            foreach (var row in claimed)
            {
                row.ClaimOwner = claim.Owner;
                row.ClaimFence = claim.Fence;
                row.ClaimUntil = now + claim.ClaimTtl;
            }

            return new ValueTask<IReadOnlyList<ClaimedOutboxMessage>>(
                claimed.Select(r => new ClaimedOutboxMessage(r.Message, r.Sequence, r.Attempts)).ToList());
        }
    }

    /// <inheritdoc />
    public ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        var wanted = messageIds.ToHashSet(StringComparer.Ordinal);
        return MarkSent(r => wanted.Contains(r.Message.MessageId), fence, ct);
    }

    /// <inheritdoc />
    public ValueTask<int> MarkSentAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var wanted = rows.Select(r => r.Sequence).ToHashSet();
        return MarkSent(r => wanted.Contains(r.Sequence), fence, ct);
    }

    /// <inheritdoc />
    public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        var wanted = messageIds.ToHashSet(StringComparer.Ordinal);
        return Release(r => wanted.Contains(r.Message.MessageId), fence, failure, ct);
    }

    /// <inheritdoc />
    public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, string failure, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var wanted = rows.Select(r => r.Sequence).ToHashSet();
        return Release(r => wanted.Contains(r.Sequence), fence, failure, ct);
    }

    private ValueTask<int> MarkSent(Func<Row, bool> wanted, long fence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var marked = 0;
            var now = _time.GetUtcNow();
            foreach (var row in Fenced(wanted, fence))
            {
                row.Status = RowStatus.Sent;
                row.SentAt = now;
                marked++;
            }

            return new ValueTask<int>(marked);
        }
    }

    private ValueTask<int> Release(Func<Row, bool> wanted, long fence, string failure, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            var released = 0;
            foreach (var row in Fenced(wanted, fence))
            {
                row.ClaimUntil = now;
                row.Attempts++;
                row.LastError = failure;
                released++;
            }

            return new ValueTask<int>(released);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            var expired = _sagas
                .Where(s => s.Value.Status == SagaStatus.Completed && s.Value.PurgeAfter <= now)
                .Select(s => s.Key)
                .Take(maxRecords)
                .ToList();
            foreach (var key in expired)
            {
                _sagas.Remove(key);
            }

            return new ValueTask<int>(expired.Count);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteSentOutboxAsync(TimeSpan minAge, int maxRows, CancellationToken ct)
    {
        RequireRetentionArguments(minAge, maxRows, ct);
        var cutoff = _time.GetUtcNow() - minAge;
        lock (_gate)
        {
            var doomed = _outbox.Where(r => r.Status == RowStatus.Sent && r.SentAt < cutoff).Take(maxRows).ToList();
            foreach (var row in doomed)
            {
                _outbox.Remove(row);
            }

            return new ValueTask<int>(doomed.Count);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteInboxAsync(TimeSpan minAge, int maxRows, CancellationToken ct)
    {
        RequireRetentionArguments(minAge, maxRows, ct);
        var cutoff = _time.GetUtcNow() - minAge;
        lock (_gate)
        {
            // A key an open transaction reserved is not in _inbox yet, so it is out of reach here, as an uncommitted row is in a database.
            var doomed = _inbox.Where(i => i.Value.HandledAt < cutoff).Select(i => i.Key).Take(maxRows).ToList();
            foreach (var key in doomed)
            {
                _inbox.Remove(key);
            }

            return new ValueTask<int>(doomed.Count);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteResolvedQuarantineAsync(TimeSpan minAge, int maxRows, CancellationToken ct)
    {
        RequireRetentionArguments(minAge, maxRows, ct);
        var cutoff = _time.GetUtcNow() - minAge;
        lock (_gate)
        {
            var doomed = _quarantine
                .Where(q => q.Value.Status != QuarantineStatus.Active && q.Value.ResolvedAt < cutoff)
                .Select(q => q.Key)
                .Take(maxRows)
                .ToList();
            foreach (var id in doomed)
            {
                _quarantine.Remove(id);
            }

            return new ValueTask<int>(doomed.Count);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteExpiredReceiptsAsync(int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);
        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            var expired = _receipts.Where(r => r.Value.ExpiresAt <= now && !_openReceiptClaims.ContainsKey(r.Key)).Select(r => r.Key).Take(maxRows).ToList();
            foreach (var key in expired)
            {
                _receipts.Remove(key);
            }

            return new ValueTask<int>(expired.Count);
        }
    }

    /// <inheritdoc />
    public ValueTask<OutboxBacklog> GetOutboxBacklogAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            long pending = 0;
            DateTimeOffset? oldest = null;
            foreach (var row in _outbox)
            {
                if (row.Status != RowStatus.Ready || row.CancelledBy is not null || row.Message.DueAt > now)
                {
                    continue;
                }

                pending++;
                if (oldest is null || row.Message.DueAt < oldest)
                {
                    oldest = row.Message.DueAt;
                }
            }

            return new ValueTask<OutboxBacklog>(new OutboxBacklog(pending, oldest));
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> QuarantineOutboxAsync(ClaimedOutboxMessage row, long fence, QuarantineEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(entry);
        var transaction = new Transaction(this);
        await using var _ = transaction.ConfigureAwait(false);
        if (!await transaction.RemoveClaimedAsync(row.Sequence, fence, ct).ConfigureAwait(false))
        {
            return false;
        }

        if (!await transaction.AddQuarantineAsync(entry, ct).ConfigureAwait(false)
            && !await transaction.AddQuarantineAsync(entry with { MessageId = null }, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The quarantine record was not written, so the outbox row stays where it is.");
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<OutboxReleaseOutcome> ReleaseQuarantinedOutboxAsync(string quarantineId, OutboxMessage message, string releasedBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        var transaction = new Transaction(this);
        await using var _ = transaction.ConfigureAwait(false);
        if (!await transaction.ResolveQuarantineAsync(quarantineId, QuarantineStatus.Replayed, releasedBy, null, ct).ConfigureAwait(false))
        {
            return OutboxReleaseOutcome.NotActive;
        }

        if (await transaction.OutboxHoldsAsync(message.Tenant, message.MessageId, ct).ConfigureAwait(false))
        {
            return OutboxReleaseOutcome.MessageIdInUse;
        }

        await transaction.StageAsync(message, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return OutboxReleaseOutcome.Released;
    }

    private static void RequireRetentionArguments(TimeSpan minAge, int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(minAge, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);
        ct.ThrowIfCancellationRequested();
    }

    /// <inheritdoc />
    public ValueTask<Lease?> TryAcquireAsync(string resource, string owner, TimeSpan ttl, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(resource);
        ArgumentException.ThrowIfNullOrEmpty(owner);
        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_leases.TryGetValue(resource, out var existing) && existing.ExpiresAt > now)
            {
                return new ValueTask<Lease?>((Lease?)null);
            }

            var token = (existing?.Token ?? 0) + 1;
            var row = new LeaseRow(owner, token, now + ttl);
            _leases[resource] = row;
            return new ValueTask<Lease?>(new Lease(resource, owner, token, row.ExpiresAt));
        }
    }

    /// <inheritdoc />
    public ValueTask<Lease?> RenewAsync(Lease lease, TimeSpan ttl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (!_leases.TryGetValue(lease.Resource, out var existing)
                || existing.Owner != lease.Owner || existing.Token != lease.FencingToken || existing.ExpiresAt <= now)
            {
                return new ValueTask<Lease?>((Lease?)null);
            }

            var row = existing with { ExpiresAt = now + ttl };
            _leases[lease.Resource] = row;
            return new ValueTask<Lease?>(new Lease(lease.Resource, row.Owner, row.Token, row.ExpiresAt));
        }
    }

    /// <inheritdoc />
    public ValueTask ReleaseAsync(Lease lease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_leases.TryGetValue(lease.Resource, out var existing) && existing.Owner == lease.Owner && existing.Token == lease.FencingToken)
            {
                _leases[lease.Resource] = existing with { ExpiresAt = now };
            }
        }

        return default;
    }

    private List<Row> Fenced(Func<Row, bool> wanted, long fence) =>
        _outbox.Where(r => wanted(r) && r.ClaimFence == fence && r.Status == RowStatus.Ready).ToList();

    private static string Normalize(string? tenant) => tenant ?? string.Empty;

    private static SagaKey Normalize(SagaKey key) => key with { Tenant = Normalize(key.Tenant) };

    private enum RowStatus
    {
        Ready,
        Sent,
    }

    private sealed class Row(OutboxMessage message, long sequence)
    {
        public OutboxMessage Message { get; } = message;

        public long Sequence { get; } = sequence;

        public RowStatus Status { get; set; }

        public DateTimeOffset? SentAt { get; set; }

        public string? ClaimOwner { get; set; }

        public long? ClaimFence { get; set; }

        public DateTimeOffset ClaimUntil { get; set; }

        public int Attempts { get; set; }

        public string? LastError { get; set; }

        // The open transaction that cancelled this row. A database row delete holds a lock until the transaction ends, so a claim
        // skips the row; this flag does the same, which keeps "cancel returned true" exact.
        public object? CancelledBy { get; set; }
    }

    private readonly record struct InboxKey(string Tenant, string Consumer, string MessageId);

    private sealed record StoredInbox(byte[] Hash, DateTimeOffset HandledAt);

    private sealed record PendingInbox(byte[] Hash, DateTimeOffset HandledAt);

    private sealed record StoredReceipt(byte[] Hash, byte[]? Result, DateTimeOffset ExpiresAt);

    private sealed class PendingReceipt(byte[] hash, DateTimeOffset expiresAt)
    {
        public byte[] Hash { get; } = hash;

        public DateTimeOffset ExpiresAt { get; } = expiresAt;

        public byte[]? Result { get; set; }
    }

    private static ReceiptKey Normalize(ReceiptKey key) => key with { Tenant = Normalize(key.Tenant) };

    private sealed record LeaseRow(string Owner, long Token, DateTimeOffset ExpiresAt);

    private sealed class Transaction(InMemoryMessageStore store) : IStoreTransaction, IReceiptTransaction, IRecurringTransaction, IQuarantineTransaction
    {
        // This transaction's adds and resolves, by ID. They overlay the committed records for its own reads and are applied at commit.
        private readonly Dictionary<string, QuarantineRecord> _pendingQuarantine = new(StringComparer.Ordinal);
        private readonly List<(string Tenant, string Consumer, string MessageId)> _heldQuarantineKeys = [];
        private readonly List<string> _heldQuarantineIds = [];

        private readonly Dictionary<ReceiptKey, PendingReceipt> _pendingReceipts = [];
        private readonly Dictionary<ReceiptKey, TaskCompletionSource> _receiptReservations = [];
        private readonly Dictionary<string, RecurringRecord> _pendingRecurring = new(StringComparer.Ordinal);
        private readonly List<string> _heldRecurring = [];

        private readonly List<OutboxMessage> _staged = [];
        private readonly List<Row> _cancelled = [];
        private readonly Dictionary<InboxKey, PendingInbox> _inbox = [];
        private readonly Dictionary<InboxKey, TaskCompletionSource> _reservations = [];
        private readonly Dictionary<SagaKey, (SagaRecord Record, int? ExpectedVersion, bool IsInsert)> _sagaWrites = [];
        private bool _done;

        public ValueTask StageAsync(OutboxMessage message, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(message);
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            _staged.Add(message);
            return default;
        }

        public ValueTask<bool> CancelStagedAsync(string messageId, string? tenant, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            var pending = _staged.RemoveAll(m => m.MessageId == messageId && Normalize(m.Tenant) == Normalize(tenant));
            if (pending > 0)
            {
                return new ValueTask<bool>(true);
            }

            lock (store._gate)
            {
                // A row another open transaction already cancelled counts as not found. A database would make this call wait for that
                // transaction; answering false is the safe side, because false never promises the message will not be sent.
                var row = store._outbox.FirstOrDefault(r => IsCancellable(r, messageId, tenant) && r.CancelledBy is null);
                if (row is null)
                {
                    return new ValueTask<bool>(false);
                }

                row.CancelledBy = this;
                _cancelled.Add(row);
                return new ValueTask<bool>(true);
            }
        }

        public async ValueTask<InboxOutcome> RecordInboxAsync(InboxEntry entry, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(entry);
            EnsureOpen();
            var key = new InboxKey(Normalize(entry.Tenant), entry.Consumer, entry.MessageId);

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (_inbox.TryGetValue(key, out var own))
                {
                    return Compare(own.Hash, entry, key);
                }

                Task? wait = null;
                lock (store._gate)
                {
                    if (store._inbox.TryGetValue(key, out var committed))
                    {
                        return Compare(committed.Hash, entry, key);
                    }

                    if (store._openReservations.TryGetValue(key, out var other))
                    {
                        wait = other.Task;
                    }
                    else
                    {
                        var reservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        store._openReservations[key] = reservation;
                        _reservations[key] = reservation;
                        _inbox[key] = new PendingInbox(entry.PayloadHash.ToArray(), store._time.GetUtcNow());
                        return InboxOutcome.Recorded;
                    }
                }

                await wait.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        public ValueTask<SagaRecord?> LoadSagaAsync(SagaKey key, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            key = Normalize(key);
            if (_sagaWrites.TryGetValue(key, out var write))
            {
                return new ValueTask<SagaRecord?>(write.Record);
            }

            lock (store._gate)
            {
                return new ValueTask<SagaRecord?>(store._sagas.TryGetValue(key, out var record) ? record : null);
            }
        }

        public ValueTask InsertSagaAsync(SagaRecord record, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(record);
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            var key = Normalize(record.Key);
            lock (store._gate)
            {
                if (_sagaWrites.ContainsKey(key) || store._sagas.ContainsKey(key))
                {
                    throw new SagaConflictException(key, $"Saga {key.SagaType} (correlation ID of {key.CorrelationId.Length} characters) already exists.");
                }
            }

            _sagaWrites[key] = (record with { Key = key }, null, true);
            return default;
        }

        public ValueTask UpdateSagaAsync(SagaRecord record, int expectedVersion, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(record);
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            var key = Normalize(record.Key);

            // The version this transaction sees: its own earlier write, as on a database, else the committed one.
            var hasEarlier = _sagaWrites.TryGetValue(key, out var earlier);
            int? seen;
            if (hasEarlier)
            {
                seen = earlier.Record.Version;
            }
            else
            {
                lock (store._gate)
                {
                    seen = store._sagas.TryGetValue(key, out var current) ? current.Version : null;
                }
            }

            if (seen != expectedVersion)
            {
                // Only the length: the correlation ID may be a business identifier (threat model F6).
                throw new SagaConflictException(key,
                    $"Saga {key.SagaType} (correlation ID of {key.CorrelationId.Length} characters) is not at version {expectedVersion}. Reload and retry.");
            }

            var isInsert = hasEarlier && earlier.IsInsert;
            var committedVersion = isInsert ? null : hasEarlier ? earlier.ExpectedVersion : expectedVersion;
            _sagaWrites[key] = (record with { Key = key, Version = expectedVersion + 1 }, committedVersion, isInsert);
            return default;
        }

        public async ValueTask<ReceiptClaim> ClaimReceiptAsync(ReceiptKey key, byte[] requestHash, TimeSpan retention, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(requestHash);
            EnsureOpen();
            key = Normalize(key);

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (_pendingReceipts.TryGetValue(key, out var own))
                {
                    return own.Hash.AsSpan().SequenceEqual(requestHash)
                        ? new ReceiptClaim(own.Result is null ? ReceiptOutcome.Claimed : ReceiptOutcome.Replay, own.Result)
                        : new ReceiptClaim(ReceiptOutcome.RequestMismatch, null);
                }

                Task? wait = null;
                lock (store._gate)
                {
                    var now = store._time.GetUtcNow();
                    if (store._receipts.TryGetValue(key, out var committed) && committed.ExpiresAt > now)
                    {
                        if (committed.Result is null)
                        {
                            throw new InvalidOperationException($"Receipt (key of {key.Key.Length} characters, scope of {key.Scope.Length} characters) was committed without a result. The transaction that claimed it must call CompleteReceiptAsync before it commits.");
                        }

                        return committed.Hash.AsSpan().SequenceEqual(requestHash)
                            ? new ReceiptClaim(ReceiptOutcome.Replay, committed.Result)
                            : new ReceiptClaim(ReceiptOutcome.RequestMismatch, null);
                    }

                    if (store._openReceiptClaims.TryGetValue(key, out var other))
                    {
                        wait = other.Task;
                    }
                    else
                    {
                        var reservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        store._openReceiptClaims[key] = reservation;
                        _receiptReservations[key] = reservation;
                        _pendingReceipts[key] = new PendingReceipt((byte[])requestHash.Clone(), now + retention);
                        return new ReceiptClaim(ReceiptOutcome.Claimed, null);
                    }
                }

                await wait.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        public ValueTask CompleteReceiptAsync(ReceiptKey key, byte[] result, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(result);
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            if (!_pendingReceipts.TryGetValue(Normalize(key), out var pending))
            {
                throw new InvalidOperationException($"This transaction did not claim a receipt (key of {key.Key.Length} characters, scope of {key.Scope.Length} characters). Call ClaimReceiptAsync first.");
            }

            pending.Result = (byte[])result.Clone();
            return default;
        }

        public ValueTask<int> PurgeReceiptsAsync(int maxRecords, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            lock (store._gate)
            {
                var now = store._time.GetUtcNow();
                var expired = store._receipts.Where(r => r.Value.ExpiresAt <= now).Select(r => r.Key).Take(maxRecords).ToList();
                foreach (var key in expired)
                {
                    store._receipts.Remove(key);
                }

                return new ValueTask<int>(expired.Count);
            }
        }

        public ValueTask<RecurringRecord> SyncRecurringAsync(string name, string schedule, DateTimeOffset firstDue, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            ArgumentException.ThrowIfNullOrEmpty(schedule);
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            lock (store._gate)
            {
                var current = _pendingRecurring.TryGetValue(name, out var own) ? own : store._recurring.GetValueOrDefault(name);
                var row = current is null
                    ? new RecurringRecord(name, schedule, firstDue, null, 0)
                    : current.Schedule == schedule ? current : current with { Schedule = schedule, NextDue = firstDue, Version = current.Version + 1 };
                _pendingRecurring[name] = row;
                return new ValueTask<RecurringRecord>(row);
            }
        }

        public ValueTask<IReadOnlyList<RecurringRecord>> ListDueRecurringAsync(int maxRecords, CancellationToken ct) => ListDue(_ => true, maxRecords, ct);

        public ValueTask<IReadOnlyList<RecurringRecord>> ListDueRecurringAsync(IReadOnlyCollection<string> names, int maxRecords, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(names);
            var wanted = names.ToHashSet(StringComparer.Ordinal);
            return ListDue(r => wanted.Contains(r.Name), maxRecords, ct);
        }

        private ValueTask<IReadOnlyList<RecurringRecord>> ListDue(Func<RecurringRecord, bool> wanted, int maxRecords, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            lock (store._gate)
            {
                var now = store._time.GetUtcNow();
                IReadOnlyList<RecurringRecord> due = store._recurring.Values.Where(r => r.NextDue <= now && wanted(r)).OrderBy(r => r.NextDue).ThenBy(r => r.Name, StringComparer.Ordinal).Take(maxRecords).ToList();
                return new ValueTask<IReadOnlyList<RecurringRecord>>(due);
            }
        }

        public ValueTask<bool> AdvanceRecurringAsync(string name, int expectedVersion, DateTimeOffset nextDue, DateTimeOffset firedDue, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            lock (store._gate)
            {
                // A database row update would make a second advance wait for the first transaction and then find the version changed.
                // Answering false at once is the same result for the caller: it stages nothing, and the next tick sees the new state.
                if (!store._recurring.TryGetValue(name, out var current) || current.Version != expectedVersion
                    || (store._recurringHeldBy.TryGetValue(name, out var holder) && !ReferenceEquals(holder, this)))
                {
                    return new ValueTask<bool>(false);
                }

                store._recurringHeldBy[name] = this;
                _heldRecurring.Add(name);
                _pendingRecurring[name] = current with { NextDue = nextDue, LastFiredDue = firedDue, Version = current.Version + 1 };
                return new ValueTask<bool>(true);
            }
        }

        public ValueTask<bool> AddQuarantineAsync(QuarantineEntry entry, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            var stored = entry with
            {
                Tenant = string.IsNullOrEmpty(entry.Tenant) ? null : entry.Tenant,
                Envelope = entry.Envelope.ToArray(),
                Payload = entry.Payload.ToArray(),
            };
            lock (store._gate)
            {
                if (store._quarantine.ContainsKey(stored.QuarantineId) || _pendingQuarantine.ContainsKey(stored.QuarantineId))
                {
                    throw new InvalidOperationException($"Quarantine ID '{stored.QuarantineId}' already exists. An ID is unique in the store.");
                }

                if (stored.MessageId is { } messageId)
                {
                    var key = (Normalize(stored.Tenant), stored.Consumer, messageId);
                    var active = VisibleQuarantine().Any(r => r.Status == QuarantineStatus.Active && SameMessage(r.Entry, key));
                    if (active || store._quarantineKeysHeldBy.ContainsKey(key))
                    {
                        return new ValueTask<bool>(false);
                    }

                    store._quarantineKeysHeldBy[key] = this;
                    _heldQuarantineKeys.Add(key);
                }

                _pendingQuarantine[stored.QuarantineId] = new QuarantineRecord(stored, store._time.GetUtcNow(), QuarantineStatus.Active, null);
                return new ValueTask<bool>(true);
            }
        }

        public ValueTask<IReadOnlyList<QuarantineRecord>> ListQuarantineAsync(QuarantineQuery query, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(query);
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            ArgumentOutOfRangeException.ThrowIfLessThan(query.MaxRecords, 1, nameof(query));
            lock (store._gate)
            {
                IReadOnlyList<QuarantineRecord> found = VisibleQuarantine()
                    .Where(r => (query.Consumer is null || r.Entry.Consumer == query.Consumer)
                        && (query.Reason is null || r.Entry.Reason == query.Reason)
                        && (query.Tenant is null || Normalize(r.Entry.Tenant) == query.Tenant)
                        && (query.Status is null || r.Status == query.Status))
                    .OrderBy(r => r.QuarantinedAt)
                    .ThenBy(r => r.Entry.QuarantineId, StringComparer.Ordinal)
                    .Take(query.MaxRecords)
                    .Select(r => query.IncludeEnvelopeAndPayload ? r : r with { Entry = r.Entry with { Envelope = ReadOnlyMemory<byte>.Empty, Payload = ReadOnlyMemory<byte>.Empty } })
                    .ToList();
                return new ValueTask<IReadOnlyList<QuarantineRecord>>(found);
            }
        }

        public ValueTask<QuarantineRecord?> GetQuarantineAsync(string quarantineId, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrEmpty(quarantineId);
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            lock (store._gate)
            {
                return new ValueTask<QuarantineRecord?>(FindQuarantine(quarantineId));
            }
        }

        public ValueTask<bool> ResolveQuarantineAsync(string quarantineId, QuarantineStatus status, string resolvedBy, string? note, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrEmpty(quarantineId);
            ArgumentException.ThrowIfNullOrEmpty(resolvedBy);
            if (status == QuarantineStatus.Active)
            {
                throw new ArgumentException("A quarantine record is resolved as Replayed or Discarded, never back to Active.", nameof(status));
            }

            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            lock (store._gate)
            {
                if (FindQuarantine(quarantineId) is not { Status: QuarantineStatus.Active } current
                    || (store._quarantineResolvingHeldBy.TryGetValue(quarantineId, out var holder) && !ReferenceEquals(holder, this)))
                {
                    return new ValueTask<bool>(false);
                }

                store._quarantineResolvingHeldBy[quarantineId] = this;
                _heldQuarantineIds.Add(quarantineId);
                _pendingQuarantine[quarantineId] = current with { Status = status, ResolvedAt = store._time.GetUtcNow(), ResolvedBy = resolvedBy, ResolutionNote = note };
                return new ValueTask<bool>(true);
            }
        }

        private QuarantineRecord? FindQuarantine(string id) =>
            _pendingQuarantine.TryGetValue(id, out var own) ? own : store._quarantine.GetValueOrDefault(id);

        private IEnumerable<QuarantineRecord> VisibleQuarantine() =>
            _pendingQuarantine.Values.Concat(store._quarantine.Values.Where(r => !_pendingQuarantine.ContainsKey(r.Entry.QuarantineId)));

        private static bool SameMessage(QuarantineEntry entry, (string Tenant, string Consumer, string MessageId) key) =>
            entry.MessageId == key.MessageId && entry.Consumer == key.Consumer && Normalize(entry.Tenant) == key.Tenant;

        public ValueTask CommitAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            try
            {
                lock (store._gate)
                {
                    foreach (var (key, write) in _sagaWrites)
                    {
                        var exists = store._sagas.TryGetValue(key, out var current);
                        if (write.IsInsert && exists)
                        {
                            throw new SagaConflictException(key, $"Saga {key.SagaType} (correlation ID of {key.CorrelationId.Length} characters) already exists.");
                        }

                        if (!write.IsInsert && (!exists || current!.Version != write.ExpectedVersion))
                        {
                            throw new SagaConflictException(key,
                                $"Saga {key.SagaType} (correlation ID of {key.CorrelationId.Length} characters) changed since it was loaded. Reload and retry.");
                        }
                    }

                    // A database enforces this with a unique key on (tenant, message ID): the second row fails the commit and nothing is applied.
                    var staging = new HashSet<(string Tenant, string MessageId)>();
                    foreach (var message in _staged)
                    {
                        var tenant = Normalize(message.Tenant);
                        if (!staging.Add((tenant, message.MessageId))
                            || store._outbox.Any(r => r.Message.MessageId == message.MessageId && Normalize(r.Message.Tenant) == tenant && !_cancelled.Contains(r)))
                        {
                            throw new InvalidOperationException(
                                $"Message ID '{message.MessageId}' is already in the outbox for this tenant. A message ID is unique within its tenant; stage a message once, or choose another ID.");
                        }
                    }

                    foreach (var (key, write) in _sagaWrites)
                    {
                        store._sagas[key] = write.Record;
                    }

                    foreach (var row in _cancelled)
                    {
                        store._outbox.Remove(row);
                    }

                    _cancelled.Clear();

                    foreach (var message in _staged)
                    {
                        store._outbox.Add(new Row(message, ++store._sequence));
                    }

                    foreach (var (key, pending) in _inbox)
                    {
                        // A replaced hash keeps the time of the first delivery, as the database stores do: the dedupe window counts from it.
                        store._inbox[key] = new StoredInbox(pending.Hash, store._inbox.TryGetValue(key, out var first) ? first.HandledAt : pending.HandledAt);
                    }

                    foreach (var (key, pending) in _pendingReceipts)
                    {
                        store._receipts[key] = new StoredReceipt(pending.Hash, pending.Result, pending.ExpiresAt);
                    }

                    foreach (var (id, record) in _pendingQuarantine)
                    {
                        store._quarantine[id] = record;
                    }

                    foreach (var (name, row) in _pendingRecurring)
                    {
                        // A sync of a schedule another transaction already created must not overwrite its newer state.
                        if (!store._recurring.TryGetValue(name, out var committed) || committed.Version <= row.Version)
                        {
                            store._recurring[name] = row;
                        }
                    }
                }
            }
            catch
            {
                End();
                throw;
            }

            End();
            return default;
        }

        public ValueTask DisposeAsync()
        {
            if (!_done)
            {
                End();
            }

            return default;
        }

        /// <summary>Takes a claimed, unsent row out of the outbox at commit. Until then no claim returns it.</summary>
        public ValueTask<bool> RemoveClaimedAsync(long sequence, long fence, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            lock (store._gate)
            {
                var row = store.Fenced(r => r.Sequence == sequence && r.CancelledBy is null, fence).SingleOrDefault();
                if (row is null)
                {
                    return new ValueTask<bool>(false);
                }

                row.CancelledBy = this;
                _cancelled.Add(row);
                return new ValueTask<bool>(true);
            }
        }

        public ValueTask<bool> OutboxHoldsAsync(string? tenant, string messageId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            EnsureOpen();
            lock (store._gate)
            {
                return new ValueTask<bool>(store._outbox.Any(r => r.Message.MessageId == messageId && Normalize(r.Message.Tenant) == Normalize(tenant)));
            }
        }

        private static bool IsCancellable(Row row, string id, string? tenant) =>
            row.Message.MessageId == id && Normalize(row.Message.Tenant) == Normalize(tenant)
            && row.Status == RowStatus.Ready && row.ClaimFence is null;

        // A replacement is written to this transaction's own inbox, which commit copies over the committed hash, so a rollback drops it.
        private InboxOutcome Compare(byte[] stored, InboxEntry received, InboxKey key)
        {
            if (stored.AsSpan().SequenceEqual(received.PayloadHash.Span))
            {
                return InboxOutcome.Duplicate;
            }

            if (!received.ReplaceOnConflict)
            {
                return InboxOutcome.IdConflict;
            }

            _inbox[key] = new PendingInbox(received.PayloadHash.ToArray(), _inbox.TryGetValue(key, out var own) ? own.HandledAt : store._inbox[key].HandledAt);
            return InboxOutcome.Replaced;
        }

        private void End()
        {
            _done = true;
            lock (store._gate)
            {
                // Rows still flagged here were not removed at commit: the transaction rolled back, so they are claimable again.
                foreach (var row in _cancelled)
                {
                    row.CancelledBy = null;
                }

                foreach (var (key, reservation) in _reservations)
                {
                    store._openReservations.Remove(key);
                    reservation.TrySetResult();
                }

                foreach (var (key, reservation) in _receiptReservations)
                {
                    store._openReceiptClaims.Remove(key);
                    reservation.TrySetResult();
                }

                foreach (var name in _heldRecurring)
                {
                    store._recurringHeldBy.Remove(name);
                }

                foreach (var key in _heldQuarantineKeys)
                {
                    store._quarantineKeysHeldBy.Remove(key);
                }

                foreach (var id in _heldQuarantineIds)
                {
                    store._quarantineResolvingHeldBy.Remove(id);
                }
            }
        }

        private void EnsureOpen()
        {
            if (_done)
            {
                throw new InvalidOperationException("The transaction has ended. Begin a new one.");
            }
        }
    }
}
