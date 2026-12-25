using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Sinew.Messaging;

namespace Sinew.Store.CosmosDb;

/// <summary>
/// A store transaction on Azure Cosmos DB. Writes are collected and applied at commit in one transactional batch, so they are atomic
/// and the batch limits apply: 100 operations and 2 MB. Not safe for use by several threads at once.
/// </summary>
/// <remarks>
/// Add your own writes with <see cref="Enlist"/>. Read your own documents through <see cref="Container"/> with
/// <see cref="PartitionKey"/>; such a read does not see what this transaction has not committed yet.
/// </remarks>
public sealed class CosmosDbStoreTransaction : IStoreTransaction, IQuarantineTransaction, IReceiptTransaction, IRecurringTransaction
{
    private static readonly TimeSpan RollbackLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CommitDocumentLifetime = TimeSpan.FromDays(1);

    private readonly CosmosDbMessageStore _store;
    private readonly CosmosPartition _partition;
    private readonly string _id = Guid.NewGuid().ToString("N");
    private readonly List<OutboxDocument> _rows = [];
    private readonly Dictionary<string, StagedDocument> _staged = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SagaDocument> _loadedSagas = new(StringComparer.Ordinal);
    private readonly List<CommitOperation> _rowDeletes = [];
    private readonly List<Action<TransactionalBatch>> _enlisted = [];

    // By document ID. A null ETag: the lock was asked for and the answer has not arrived.
    private readonly Dictionary<string, string?> _locks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _holds = new(StringComparer.Ordinal);
    private bool _ended;

    internal CosmosDbStoreTransaction(CosmosDbMessageStore store)
    {
        _store = store;
        _partition = store.Partition;
    }

    private enum WriteKind
    {
        Create,
        Upsert,
        Replace,
        Resolve,
    }

    /// <summary>The container of the store.</summary>
    public Container Container => _partition.Container;

    /// <summary>The partition key value of the store. Documents you enlist must have it.</summary>
    public PartitionKey PartitionKey => _partition.Key;

    /// <summary>
    /// Adds one write of your own to the commit. Call it once per operation. It is applied with the store's writes or not at all, and
    /// counts toward the 100 operations of the batch.
    /// </summary>
    /// <param name="addOperation">
    /// Adds exactly one operation to the batch, for example <c>batch =&gt; batch.CreateItem(order)</c>. It runs again when the commit is
    /// repeated, so it must add the same operation each time. Do not call <c>ExecuteAsync</c>.
    /// </param>
    /// <exception cref="InvalidOperationException">The transaction has ended.</exception>
    public void Enlist(Action<TransactionalBatch> addOperation)
    {
        ArgumentNullException.ThrowIfNull(addOperation);
        EnsureOpen();
        _enlisted.Add(addOperation);
    }

    /// <inheritdoc />
    public ValueTask StageAsync(OutboxMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        var row = OutboxDocument.From(message);
        row.CommitId = _id;
        _rows.Add(row);
        return default;
    }

    /// <inheritdoc />
    public async ValueTask<bool> CancelStagedAsync(string messageId, string? tenant, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(messageId);
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        var id = DocumentId.Outbox(tenant, messageId);
        if (_rows.RemoveAll(row => row.Id == id) > 0)
        {
            return true;
        }

        if (_holds.ContainsKey(id))
        {
            return false;
        }

        // Asks the row itself instead of reading it first: a read may lag behind another process's commit, a write does not.
        var now = _store.Now;
        PatchOperation[] hold = [PatchOperation.Set("/heldUntil", StoreTime.Text(now + _store.LockDuration)), PatchOperation.Set("/heldBy", _id)];
        var etag = await _partition.TryPatchAsync(id, hold, PatchCondition.NeverClaimed(now), ct).ConfigureAwait(false)
            ?? await FindOwnHoldAsync(id, ct).ConfigureAwait(false);
        if (etag is null)
        {
            return false;
        }

        _holds.Add(id, etag);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<InboxOutcome> RecordInboxAsync(InboxEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        EnsureOpen();
        var id = DocumentId.Inbox(entry.Tenant, entry.Consumer, entry.MessageId);
        var known = Staged<InboxDocument>(id);
        if (known is null)
        {
            await LockAsync(id, ct).ConfigureAwait(false);
            known = await _partition.ReadAsync<InboxDocument>(id, ct).ConfigureAwait(false);
        }

        if (known is not null)
        {
            var same = known.PayloadHash.Span.SequenceEqual(entry.PayloadHash.Span);
            if (same || !entry.ReplaceOnConflict)
            {
                await UnlockUnlessStagedAsync(id, ct).ConfigureAwait(false);
                return same ? InboxOutcome.Duplicate : InboxOutcome.IdConflict;
            }
        }

        // Under the lock an upsert cannot meet a concurrent write, and it still works when retention deletes the old record meanwhile.
        Stage(WriteKind.Upsert, new InboxDocument
        {
            Id = id,
            Tenant = entry.Tenant ?? "",
            Consumer = entry.Consumer,
            MessageId = entry.MessageId,
            PayloadHash = entry.PayloadHash.ToArray(),
            HandledAt = known?.HandledAt ?? _store.Now,
        });
        return known is null ? InboxOutcome.Recorded : InboxOutcome.Replaced;
    }

    /// <inheritdoc />
    public async ValueTask<SagaRecord?> LoadSagaAsync(SagaKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        var id = DocumentId.Saga(key);
        return (Staged<SagaDocument>(id) ?? await ReadSagaAsync(id, ct).ConfigureAwait(false))?.ToRecord();
    }

    /// <inheritdoc />
    public ValueTask InsertSagaAsync(SagaRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        var document = SagaDocument.From(record, record.Version);
        if (_staged.ContainsKey(document.Id) || _loadedSagas.ContainsKey(document.Id))
        {
            throw SagaExists(record.Key);
        }

        Stage(WriteKind.Create, document, onConflict: () => SagaExists(record.Key));
        return default;
    }

    /// <inheritdoc />
    public async ValueTask UpdateSagaAsync(SagaRecord record, int expectedVersion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        var key = record.Key;
        var document = SagaDocument.From(record, expectedVersion + 1);
        var seen = Staged<SagaDocument>(document.Id)
            ?? _loadedSagas.GetValueOrDefault(document.Id)
            ?? await ReadSagaAsync(document.Id, ct).ConfigureAwait(false);
        if (seen?.Version != expectedVersion)
        {
            throw new SagaConflictException(key,
                $"Saga {key.SagaType} (correlation ID of {key.CorrelationId.Length} characters) is not at version {expectedVersion}. Reload and retry.");
        }

        if (_staged.TryGetValue(document.Id, out var staged) && staged.Kind == WriteKind.Create)
        {
            Stage(WriteKind.Create, document, onConflict: () => SagaExists(key));
            return;
        }

        Stage(WriteKind.Replace, document, staged?.ETag ?? seen.ETag, () => new SagaConflictException(key,
            $"Saga {key.SagaType} (correlation ID of {key.CorrelationId.Length} characters) changed since it was loaded. Reload and retry."));
    }

    /// <inheritdoc />
    public async ValueTask<ReceiptClaim> ClaimReceiptAsync(ReceiptKey key, byte[] requestHash, TimeSpan retention, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requestHash);
        EnsureOpen();
        var id = DocumentId.Receipt(key);
        if (Staged<ReceiptDocument>(id) is { } own)
        {
            return own.RequestHash.Span.SequenceEqual(requestHash)
                ? new ReceiptClaim(own.Result is null ? ReceiptOutcome.Claimed : ReceiptOutcome.Replay, own.Result)
                : new ReceiptClaim(ReceiptOutcome.RequestMismatch, null);
        }

        await LockAsync(id, ct).ConfigureAwait(false);
        var committed = await _partition.ReadAsync<ReceiptDocument>(id, ct).ConfigureAwait(false);
        var now = _store.Now;
        if (committed is not null && committed.ExpiresAt > now)
        {
            await UnlockUnlessStagedAsync(id, ct).ConfigureAwait(false);
            if (committed.Result is null)
            {
                throw new InvalidOperationException($"Receipt ({Describe(key)}) was committed without a result. The transaction that claimed it must call CompleteReceiptAsync before it commits.");
            }

            return committed.RequestHash.Span.SequenceEqual(requestHash)
                ? new ReceiptClaim(ReceiptOutcome.Replay, committed.Result)
                : new ReceiptClaim(ReceiptOutcome.RequestMismatch, null);
        }

        Stage(WriteKind.Upsert, new ReceiptDocument
        {
            Id = id,
            Tenant = key.Tenant ?? "",
            Scope = key.Scope,
            Key = key.Key,
            RequestHash = (byte[])requestHash.Clone(),
            ExpiresAt = now + retention,
        });
        return new ReceiptClaim(ReceiptOutcome.Claimed, null);
    }

    /// <inheritdoc />
    public ValueTask CompleteReceiptAsync(ReceiptKey key, byte[] result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        var receipt = Staged<ReceiptDocument>(DocumentId.Receipt(key))
            ?? throw new InvalidOperationException($"This transaction did not claim a receipt ({Describe(key)}). Call ClaimReceiptAsync first.");
        receipt.Result = (byte[])result.Clone();
        return default;
    }

    /// <inheritdoc />
    /// <remarks>The receipts are deleted at once, not at commit, so their number is not limited by the size of a transaction.</remarks>
    public ValueTask<int> PurgeReceiptsAsync(int maxRecords, CancellationToken ct)
    {
        EnsureOpen();
        return _store.DeleteExpiredReceiptsAsync(maxRecords, ct);
    }

    /// <inheritdoc />
    public async ValueTask<RecurringRecord> SyncRecurringAsync(string name, string schedule, DateTimeOffset firstDue, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(schedule);
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        var id = DocumentId.Recurring(name);
        var current = Staged<RecurringDocument>(id) ?? await _partition.ReadAsync<RecurringDocument>(id, ct).ConfigureAwait(false);
        if (current?.Schedule != schedule && !_staged.ContainsKey(id))
        {
            await LockAsync(id, ct).ConfigureAwait(false);
            current = await _partition.ReadAsync<RecurringDocument>(id, ct).ConfigureAwait(false);
        }

        if (current?.Schedule == schedule)
        {
            await UnlockUnlessStagedAsync(id, ct).ConfigureAwait(false);
            return current.ToRecord();
        }

        var row = current is null
            ? new RecurringRecord(name, schedule, firstDue, null, 0)
            : current.ToRecord() with { Schedule = schedule, NextDue = firstDue, Version = current.Version + 1 };
        Stage(WriteKind.Upsert, RecurringDocument.From(row));
        return row;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RecurringRecord>> ListDueRecurringAsync(int maxRecords, CancellationToken ct) => ListDueAsync(null, maxRecords, ct);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RecurringRecord>> ListDueRecurringAsync(IReadOnlyCollection<string> names, int maxRecords, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(names);
        return ListDueAsync([.. names], maxRecords, ct);
    }

    /// <inheritdoc />
    public async ValueTask<bool> AdvanceRecurringAsync(string name, int expectedVersion, DateTimeOffset nextDue, DateTimeOffset firedDue, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        var id = DocumentId.Recurring(name);
        var current = Staged<RecurringDocument>(id);
        if (current is null)
        {
            if (!await TryLockAsync(id, ct).ConfigureAwait(false))
            {
                return false;
            }

            current = await _partition.ReadAsync<RecurringDocument>(id, ct).ConfigureAwait(false);
        }

        if (current is null || current.Version != expectedVersion)
        {
            await UnlockUnlessStagedAsync(id, ct).ConfigureAwait(false);
            return false;
        }

        Stage(WriteKind.Upsert, RecurringDocument.From(current.ToRecord() with { NextDue = nextDue, LastFiredDue = firedDue, Version = expectedVersion + 1 }));
        return true;
    }

    /// <inheritdoc />
    /// <remarks>A duplicate that another open transaction is adding makes this call wait for that transaction.</remarks>
    public async ValueTask<bool> AddQuarantineAsync(QuarantineEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        var document = QuarantineDocument.From(entry, _store.Now);
        if (_staged.ContainsKey(document.Id) || await _partition.ReadAsync<WitnessDocument>(document.Id, ct).ConfigureAwait(false) is not null)
        {
            throw QuarantineIdExists(entry.QuarantineId);
        }

        if (document.ActiveKey is { } activeKey)
        {
            if (StagedQuarantine().Any(record => record.ActiveKey == activeKey))
            {
                return false;
            }

            await LockAsync(activeKey, ct).ConfigureAwait(false);
            var active = await _partition.QueryAsync<string>(
                new QueryDefinition("SELECT VALUE c.id FROM c WHERE c.sinewType = @type AND c.activeKey = @activeKey")
                    .WithParameter("@type", DocumentType.Quarantine)
                    .WithParameter("@activeKey", activeKey),
                ct).ConfigureAwait(false);
            if (active.Any(id => !_staged.ContainsKey(id)))
            {
                await UnlockAsync(activeKey, ct).ConfigureAwait(false);
                return false;
            }
        }

        Stage(WriteKind.Create, document, onConflict: () => QuarantineIdExists(entry.QuarantineId));
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<QuarantineRecord>> ListQuarantineAsync(QuarantineQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(query.MaxRecords, 1);
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        var own = StagedQuarantine().ToList();
        var committed = await _partition.QueryAsync<QuarantineDocument>(ListQuery(query, own.Count), ct).ConfigureAwait(false);
        return committed
            .Where(record => !_staged.ContainsKey(record.Id))
            .Concat(own.Where(record => Matches(record, query)))
            .OrderBy(static record => record.ListKey, StringComparer.Ordinal)
            .Take(query.MaxRecords)
            .Select(record => record.ToRecord(query.IncludeEnvelopeAndPayload))
            .ToList();
    }

    /// <inheritdoc />
    public async ValueTask<QuarantineRecord?> GetQuarantineAsync(string quarantineId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(quarantineId);
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        var id = DocumentId.Quarantine(quarantineId);
        return (Staged<QuarantineDocument>(id) ?? await _partition.ReadAsync<QuarantineDocument>(id, ct).ConfigureAwait(false))?.ToRecord();
    }

    /// <inheritdoc />
    /// <remarks>A record that another open transaction is resolving is answered with <see langword="false"/> at once.</remarks>
    public async ValueTask<bool> ResolveQuarantineAsync(string quarantineId, QuarantineStatus status, string resolvedBy, string? note, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(quarantineId);
        ArgumentException.ThrowIfNullOrEmpty(resolvedBy);
        if (status == QuarantineStatus.Active)
        {
            throw new ArgumentException("A quarantine record is resolved as Replayed or Discarded, never back to Active.", nameof(status));
        }

        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        var id = DocumentId.Quarantine(quarantineId);
        var isOwn = _staged.TryGetValue(id, out var staged);
        var record = (QuarantineDocument?)staged?.Document;
        if (!isOwn)
        {
            if (!await TryLockAsync(id, ct).ConfigureAwait(false))
            {
                return false;
            }

            record = await _partition.ReadAsync<QuarantineDocument>(id, ct).ConfigureAwait(false);
        }

        if (record is not { Status: QuarantineStatus.Active })
        {
            await UnlockUnlessStagedAsync(id, ct).ConfigureAwait(false);
            return false;
        }

        record.Status = status;
        record.ResolvedAt = _store.Now;
        record.ResolvedBy = resolvedBy;
        record.ResolutionNote = note;
        record.ActiveKey = null;
        if (!isOwn)
        {
            Stage(WriteKind.Resolve, record, record.ETag);
        }

        return true;
    }

    /// <inheritdoc />
    /// <exception cref="SagaConflictException">A saga changed since it was loaded, or was inserted by another transaction.</exception>
    /// <exception cref="InvalidOperationException">
    /// The transaction does not fit one transactional batch, a message ID is taken, a lock was lost, or Azure Cosmos DB did not say whether
    /// the commit was applied. The message says which, and only the last leaves the outcome open.
    /// </exception>
    /// <exception cref="CosmosException">Azure Cosmos DB refused the commit, or an enlisted write. Nothing was committed.</exception>
    public async ValueTask CommitAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        _ended = true;
        try
        {
            if (_rows.Count + _staged.Count + _holds.Count + _rowDeletes.Count + _enlisted.Count > 0)
            {
                await _store.Committer.CommitAsync(Plan(), ct).ConfigureAwait(false);
                foreach (var held in _locks.Where(static held => held.Value is not null).ToList())
                {
                    _locks.Remove(held.Key);
                }

                _holds.Clear();
            }
        }
        finally
        {
            await RollBackAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Rolls back unless the transaction was committed: its writes are dropped, and its locks are released.</summary>
    /// <returns>A task.</returns>
    public async ValueTask DisposeAsync()
    {
        _ended = true;
        await RollBackAsync().ConfigureAwait(false);
    }

    /// <summary>Deletes a claimed outbox row at commit.</summary>
    /// <returns><see langword="false"/> when the claim no longer holds.</returns>
    internal async Task<bool> DeleteClaimedAsync(ClaimedOutboxMessage row, long fence, CancellationToken ct)
    {
        var id = DocumentId.Outbox(row.Message.Tenant, row.Message.MessageId);
        var current = await _partition.ReadAsync<OutboxDocument>(id, ct).ConfigureAwait(false);
        if (current is null || current.ClaimKey is null || current.Sequence != row.Sequence || current.ClaimFence != fence)
        {
            return false;
        }

        _rowDeletes.Add(new(CosmosPartition.Delete(id, current.ETag!), 0, static _ => new ClaimLostException()));
        return true;
    }

    private static string Describe(ReceiptKey key) => $"key of {key.Key.Length} characters, scope of {key.Scope.Length} characters";

    private static SagaConflictException SagaExists(SagaKey key) =>
        new(key, $"Saga {key.SagaType} (correlation ID of {key.CorrelationId.Length} characters) already exists.");

    private static InvalidOperationException QuarantineIdExists(string quarantineId) =>
        new($"Quarantine ID '{quarantineId}' already exists. An ID is unique in the store.");

    private static InvalidOperationException LockLost() => new(
        $"The transaction was not committed: it was open longer than {nameof(CosmosDbStoreOptions)}.{nameof(CosmosDbStoreOptions.LockDuration)} and another transaction took over the same message, key, schedule or record. Shorten the transaction or raise the duration.");

    private static bool Matches(QuarantineDocument record, QuarantineQuery query) =>
        (query.Consumer is null || record.Consumer == query.Consumer)
        && (query.Reason is null || record.Reason == query.Reason)
        && (query.Tenant is null || record.Tenant == query.Tenant)
        && (query.Status is null || record.Status == query.Status);

    // Asks for as many more records as this transaction changed, because those are replaced by its own versions.
    private static QueryDefinition ListQuery(QuarantineQuery query, int changed)
    {
        const string withoutBytes =
            "c.id, c.quarantineId, c.tenant, c.consumer, c.messageId, c.reason, c.description, c.deliveryCount, c.quarantinedAt, c.listKey, c.status, c.resolvedAt, c.resolvedBy, c.resolutionNote";
        var parameters = new List<(string Name, object Value)>
        {
            ("@max", (int)Math.Min(int.MaxValue, (long)query.MaxRecords + changed)),
            ("@type", DocumentType.Quarantine),
        };
        var text = new StringBuilder("SELECT TOP @max ")
            .Append(query.IncludeEnvelopeAndPayload ? "*" : withoutBytes)
            .Append(" FROM c WHERE c.sinewType = @type");
        Filter("consumer", query.Consumer);
        Filter("reason", query.Reason);
        Filter("tenant", query.Tenant);
        Filter("status", (int?)query.Status);
        text.Append(" ORDER BY c.listKey");
        return parameters.Aggregate(new QueryDefinition(text.ToString()), static (definition, parameter) => definition.WithParameter(parameter.Name, parameter.Value));

        void Filter(string property, object? value)
        {
            if (value is not null)
            {
                text.Append(" AND c.").Append(property).Append(" = @").Append(property);
                parameters.Add(("@" + property, value));
            }
        }
    }

    private async ValueTask<IReadOnlyList<RecurringRecord>> ListDueAsync(string[]? names, int maxRecords, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsureOpen();
        var query = new QueryDefinition(
                "SELECT TOP @max * FROM c WHERE c.sinewType = @type AND c.nextDue <= @now"
                + (names is null ? "" : " AND ARRAY_CONTAINS(@names, c.name)")
                + " ORDER BY c.dueKey")
            .WithParameter("@max", maxRecords)
            .WithParameter("@type", DocumentType.Recurring)
            .WithParameter("@now", StoreTime.Text(_store.Now));
        if (names is not null)
        {
            query = query.WithParameter("@names", names);
        }

        var due = await _partition.QueryAsync<RecurringDocument>(query, ct).ConfigureAwait(false);
        return due.Select(static document => document.ToRecord()).ToList();
    }

    private async Task<SagaDocument?> ReadSagaAsync(string id, CancellationToken ct)
    {
        var saga = await _partition.ReadAsync<SagaDocument>(id, ct).ConfigureAwait(false);
        if (saga is not null)
        {
            _loadedSagas[id] = saga;
        }

        return saga;
    }

    private async Task<string?> FindOwnHoldAsync(string id, CancellationToken ct)
    {
        var row = await _partition.ReadAsync<OutboxDocument>(id, ct).ConfigureAwait(false);
        return row?.HeldBy == _id && row.ClaimKey is not null && row.ClaimFence is null ? row.ETag : null;
    }

    private T? Staged<T>(string id)
        where T : StoreDocument => _staged.TryGetValue(id, out var staged) ? (T)staged.Document : null;

    private IEnumerable<QuarantineDocument> StagedQuarantine() => _staged.Values.Select(static staged => staged.Document).OfType<QuarantineDocument>();

    private void Stage(WriteKind kind, StoreDocument document, string? etag = null, Func<Exception>? onConflict = null)
    {
        document.CommitId = _id;
        _staged[document.Id] = new StagedDocument(kind, document, etag, onConflict ?? LockLost);
    }

    // Callers read the document after they have the lock, never before. Taking the lock is a write, and it moves this client's session
    // past the commit that released the lock, so under session consistency the read sees what another process committed.
    private async Task LockAsync(string id, CancellationToken ct)
    {
        var lockId = DocumentId.Lock(id);
        if (_locks.GetValueOrDefault(lockId) is not null)
        {
            return;
        }

        _locks[lockId] = null;
        _locks[lockId] = await _store.Locks.AcquireAsync(lockId, _id, ct).ConfigureAwait(false);
    }

    private async Task<bool> TryLockAsync(string id, CancellationToken ct)
    {
        var lockId = DocumentId.Lock(id);
        if (_locks.GetValueOrDefault(lockId) is not null)
        {
            return true;
        }

        _locks[lockId] = null;
        if (await _store.Locks.TryAcquireAsync(lockId, _id, ct).ConfigureAwait(false) is { } etag)
        {
            _locks[lockId] = etag;
            return true;
        }

        _locks.Remove(lockId);
        return false;
    }

    private Task UnlockUnlessStagedAsync(string id, CancellationToken ct) => _staged.ContainsKey(id) ? Task.CompletedTask : UnlockAsync(id, ct);

    // Nothing depends on the key any more, so another transaction need not wait for this one to end.
    private async Task UnlockAsync(string id, CancellationToken ct)
    {
        var lockId = DocumentId.Lock(id);
        if (_locks.TryGetValue(lockId, out var etag))
        {
            await _store.Locks.ReleaseAsync(lockId, _id, etag, ct).ConfigureAwait(false);
            _locks.Remove(lockId);
        }
    }

    private CommitPlan Plan()
    {
        var after = new List<CommitOperation>(_staged.Count + _locks.Count + _enlisted.Count + 1);
        after.AddRange(_staged.Values.Select(Write));
        after.AddRange(_locks.Where(static held => held.Value is not null).Select(static held =>
            new CommitOperation(CosmosPartition.Delete(held.Key, held.Value!), 0, static _ => LockLost())));

        // Sagas and schedules are overwritten by the next commit and enlisted writes are not the store's, so without one of the other
        // documents the commit leaves a trace of its own.
        var witness = _rows.Count > 0
            ? _rows[0].Id
            : _staged.Values.FirstOrDefault(static staged => staged.Document is InboxDocument or ReceiptDocument or QuarantineDocument)?.Document.Id;
        if (witness is null)
        {
            witness = DocumentId.Commit(_id);
            var trace = _partition.Serialize(new CommitDocument { Id = witness, CommitId = _id, Ttl = (int)CommitDocumentLifetime.TotalSeconds });
            after.Add(new(CosmosPartition.Create(trace), trace.Length, static status => CosmosPartition.Failure(status, 0, null, 0, "commit a transaction. Nothing was committed")));
        }

        after.AddRange(_enlisted.Select(static (add, index) => new CommitOperation(add, 0, status => new CosmosException(
            $"Enlisted write {index + 1} was refused with status {(int)status}. Nothing was committed.", status, 0, null, 0), IsEnlisted: true)));
        var restaged = _rows.Select(static row => row.Id).ToHashSet(StringComparer.Ordinal);
        return new CommitPlan
        {
            Rows = _rows,
            CancelledRows = _holds,
            BeforeRows =
            [
                .. _rowDeletes,
                .. _holds.Where(held => !restaged.Contains(held.Key)).Select(static held =>
                    new CommitOperation(CosmosPartition.Delete(held.Key, held.Value), 0, static _ => Committer.CancelLost())),
            ],
            AfterRows = after,
            WitnessId = witness,
            CommitId = _id,
        };
    }

    private CommitOperation Write(StagedDocument staged)
    {
        var id = staged.Document.Id;
        if (staged is { Kind: WriteKind.Resolve, Document: QuarantineDocument record })
        {
            return new(CosmosPartition.Patch(id, Resolution(record), PatchCondition.Version(staged.ETag!)), 0, _ => staged.OnConflict());
        }

        var bytes = _partition.Serialize(staged.Document);
        return new(
            staged.Kind switch
            {
                WriteKind.Create => CosmosPartition.Create(bytes),
                WriteKind.Replace => CosmosPartition.Replace(id, bytes, staged.ETag!),
                _ => CosmosPartition.Upsert(bytes),
            },
            bytes.Length,
            _ => staged.OnConflict());
    }

    // A patch and not a replace: the envelope and payload may be large, and a replayed message is written in the same batch.
    private static List<PatchOperation> Resolution(QuarantineDocument record)
    {
        List<PatchOperation> operations =
        [
            PatchOperation.Set("/status", (int)record.Status),
            PatchOperation.Set("/resolvedAt", StoreTime.Text(record.ResolvedAt!.Value)),
            PatchOperation.Set("/resolvedBy", record.ResolvedBy),
            PatchOperation.Set("/commitId", record.CommitId),
        ];
        if (record.ResolutionNote is { } note)
        {
            operations.Add(PatchOperation.Set("/resolutionNote", note));
        }

        if (record.MessageId is not null)
        {
            operations.Add(PatchOperation.Remove("/activeKey"));
        }

        return operations;
    }

    // Not cancellable by the caller, and bounded: what cannot be released expires.
    private async Task RollBackAsync()
    {
        if (_locks.Count + _holds.Count == 0)
        {
            return;
        }

        using var limit = new CancellationTokenSource(RollbackLimit);
        PatchOperation[] free = [PatchOperation.Set("/heldUntil", "")];
        var releases = _locks
            .Select(held => _store.Locks.ReleaseAsync(held.Key, _id, held.Value, limit.Token))
            .Concat(_holds.Select(held => (Task)_partition.TryPatchAsync(held.Key, free, PatchCondition.Version(held.Value), limit.Token)))
            .ToList();
        var count = releases.Count;
        _locks.Clear();
        _holds.Clear();
        try
        {
            await Task.WhenAll(releases).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is CosmosException or HttpRequestException or IOException or OperationCanceledException or TimeoutException)
        {
            _store.Telemetry.RollbackIncomplete(count, exception);
        }
    }

    private void EnsureOpen()
    {
        if (_ended)
        {
            throw new InvalidOperationException("The transaction has ended. Begin a new one.");
        }
    }

    private sealed record StagedDocument(WriteKind Kind, StoreDocument Document, string? ETag, Func<Exception> OnConflict);
}

/// <summary>A claimed row was taken by a newer owner before the transaction that removes it committed.</summary>
internal sealed class ClaimLostException() : InvalidOperationException("The claim on the outbox row was lost. Nothing was committed.");
