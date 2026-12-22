using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;

namespace Sinew.Store.EntityFrameworkCore;

/// <summary>
/// A store transaction over an application <see cref="DbContext"/>. It comes in two forms:
/// <list type="bullet">
/// <item><description><b>Joined</b> (<see cref="EfCoreMessageStore{TContext}.Join"/>): staged messages are added to the context's
/// change tracker and written by the application's own <c>SaveChanges</c>, in whatever transaction EF Core opens or the application
/// began. <see cref="CommitAsync"/> does nothing and the transaction never rolls back or disposes anything.</description></item>
/// <item><description><b>Owned</b> (<see cref="IMessageStore.BeginTransactionAsync"/>): a context of its own with an open database
/// transaction. Every write runs at once inside it, and <see cref="CommitAsync"/> commits. A consumer handler can write business
/// data through <see cref="Context"/> in the same transaction as the inbox record.</description></item>
/// </list>
/// Inbox and saga writes, which must report their outcome, run as SQL on the transaction's connection in both forms; in the joined
/// form they need a database transaction that the application has already begun.
/// </summary>
/// <typeparam name="TContext">The application's context type.</typeparam>
public sealed class EfCoreStoreTransaction<TContext> : IStoreTransaction, IReceiptTransaction, IRecurringTransaction, IQuarantineTransaction, IScopedStoreTransaction
    where TContext : DbContext
{
    private readonly StoreDialect _dialect;
    private readonly TimeProvider _time;
    private readonly AsyncServiceScope? _scope;
    private readonly IDbContextTransaction? _owned;
    private readonly PendingSequence? _pending;

    // Receipts this transaction claimed; completing any other key is a programming error.
    private readonly HashSet<ReceiptKey> _claimedReceipts = [];
    private bool _done;

    internal EfCoreStoreTransaction(StoreDialect dialect, TimeProvider time, TContext context, AsyncServiceScope? scope, IDbContextTransaction? owned)
    {
        _dialect = dialect;
        _time = time;
        Context = context;
        _scope = scope;
        _owned = owned;
        if (dialect is SqlServerDialect sqlServer)
        {
            // A joined transaction shares its list with the commit interceptor through the context; an owned one commits itself.
            _pending = owned is null ? CommitOrder.For(context, sqlServer) : new PendingSequence(sqlServer);
        }
    }

    /// <summary>
    /// The context. In an owned transaction its database transaction is open, so entities saved through it commit or roll back with the
    /// inbox record and staged messages. In a joined transaction it is the application's context.
    /// </summary>
    public TContext Context { get; }

    /// <summary>The scope <see cref="Context"/> was resolved in, for an owned transaction of a store with <see cref="EfCoreStoreOptions.ShareContextWithHandlers"/>; otherwise <see langword="null"/>.</summary>
    public IServiceProvider? Services { get; internal init; }

    /// <inheritdoc />
    public async ValueTask StageAsync(OutboxMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        EnsureOpen();
        var key = new OutboxKey(message.Tenant ?? string.Empty, message.MessageId);
        if (_owned is null)
        {
            // Saved by the application's SaveChanges. Nothing is written here, so the row is not visible to a reader when this returns.
            Context.Set<OutboxRow>().Add(OutboxRow.From(message));
        }
        else
        {
            var (connection, transaction) = Raw();
            var command = Db.Command(connection, transaction, _dialect.Stage)
                .With("message_id", DbType.String, key.MessageId)
                .With("tenant", DbType.String, key.Tenant)
                .With("message_type", DbType.String, message.MessageType)
                .With("contract_version", DbType.Int32, message.ContractVersion)
                .With("destination", DbType.String, message.Destination)
                .With("topic", DbType.String, message.Topic)
                .With("ordering_key", DbType.String, message.OrderingKey)
                .With("shard", DbType.Int32, message.Shard)
                .With("envelope", DbType.Binary, message.Envelope)
                .With("payload", DbType.Binary, message.Payload)
                .With("payload_hash", DbType.Binary, message.PayloadHash)
                .WithTime("due_at", message.DueAt)
                .With("stage_ordinal", DbType.Int64, OutboxRow.NextOrdinal());
            await using (command.ConfigureAwait(false))
            {
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        _pending?.Add(key);
    }

    /// <inheritdoc />
    public async ValueTask<bool> CancelStagedAsync(string messageId, string? tenant, CancellationToken ct)
    {
        EnsureOpen();
        var id = messageId;
        var owner = tenant ?? string.Empty;

        // A joined transaction may not have saved the row yet: cancelling then is just forgetting it.
        if (Context.ChangeTracker.Entries<OutboxRow>().FirstOrDefault(e => IsPendingInsert(e, owner, id)) is { } pending)
        {
            pending.State = EntityState.Detached;
            _pending?.Remove(owner, id);
            return true;
        }

        var (connection, transaction) = Raw();
        var command = Db.Command(connection, transaction, _dialect.Counted(_dialect.CancelStaged))
            .With("message_id", DbType.String, id)
            .With("tenant", DbType.String, owner);
        await using (command.ConfigureAwait(false))
        {
            var removed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
            if (removed)
            {
                _pending?.Remove(owner, id);
            }

            return removed;
        }
    }

    /// <inheritdoc />
    public async ValueTask<InboxOutcome> RecordInboxAsync(InboxEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        EnsureOpen();
        var (connection, transaction) = Raw();
        var tenant = entry.Tenant ?? string.Empty;
        var id = entry.MessageId;

        // The insert waits for an in-progress transaction that holds the same key, then reports the outcome: inserted if that
        // transaction rolled back, nothing if it committed.
        var insert = Db.Command(connection, transaction, _dialect.Counted(_dialect.RecordInbox))
            .With("tenant", DbType.String, tenant)
            .With("consumer", DbType.String, entry.Consumer)
            .With("message_id", DbType.String, id)
            .With("hash", DbType.Binary, entry.PayloadHash)
            .WithTime("now", _time.GetUtcNow());
        await using (insert.ConfigureAwait(false))
        {
            if (await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1)
            {
                return InboxOutcome.Recorded;
            }
        }

        var read = Db.Command(connection, transaction, _dialect.ReadInbox)
            .With("tenant", DbType.String, tenant)
            .With("consumer", DbType.String, entry.Consumer)
            .With("message_id", DbType.String, id);
        await using (read.ConfigureAwait(false))
        {
            var stored = (byte[]?)await read.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (stored is not null && stored.AsSpan().SequenceEqual(entry.PayloadHash.Span))
            {
                return InboxOutcome.Duplicate;
            }

            if (!entry.ReplaceOnConflict || stored is null)
            {
                return InboxOutcome.IdConflict;
            }
        }

        // Same transaction as the handler: a failed handler rolls the new hash back, so the redelivery is judged against the old one.
        var replace = Db.Command(connection, transaction, _dialect.ReplaceInboxHash)
            .With("tenant", DbType.String, tenant)
            .With("consumer", DbType.String, entry.Consumer)
            .With("message_id", DbType.String, id)
            .With("hash", DbType.Binary, entry.PayloadHash);
        await using (replace.ConfigureAwait(false))
        {
            await replace.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return InboxOutcome.Replaced;
    }

    /// <inheritdoc />
    public async ValueTask<SagaRecord?> LoadSagaAsync(SagaKey key, CancellationToken ct)
    {
        EnsureOpen();
        var (connection, transaction) = Raw();
        var command = SagaKeyCommand(connection, transaction, _dialect.LoadSaga, key);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    return null;
                }

                return new SagaRecord
                {
                    Key = key with { Tenant = key.Tenant ?? string.Empty },
                    Id = MessageIds.ToGuid(reader.GetString(0)),
                    Version = reader.GetInt32(1),
                    Status = (SagaStatus)reader.GetInt16(2),
                    StateSchemaVersion = reader.GetInt32(3),
                    State = reader.GetFieldValue<byte[]>(4),
                    RecentMessageIds = MessageIds.Unpack(reader.GetString(5)),
                    TimeoutId = reader.IsDBNull(6) ? null : reader.GetString(6),
                    TimeoutGeneration = reader.GetInt32(7),
                    CompletedAt = reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
                    PurgeAfter = reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
                };
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask InsertSagaAsync(SagaRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        EnsureOpen();
        var (connection, transaction) = Raw();
        var command = SagaKeyCommand(connection, transaction, _dialect.Counted(_dialect.InsertSaga), record.Key);
        AddSagaValues(command, record);
        await using (command.ConfigureAwait(false))
        {
            // The statement inserts nothing instead of raising a unique violation, which keeps the transaction usable after a conflict.
            if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
            {
                throw new SagaConflictException(record.Key, $"Saga {record.Key.SagaType} (correlation ID of {record.Key.CorrelationId.Length} characters) already exists.");
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask UpdateSagaAsync(SagaRecord record, int expectedVersion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        EnsureOpen();
        var (connection, transaction) = Raw();
        var command = SagaKeyCommand(connection, transaction, _dialect.Counted(_dialect.UpdateSaga), record.Key);
        AddSagaValues(command, record);
        command.With("expected", DbType.Int32, expectedVersion);
        await using (command.ConfigureAwait(false))
        {
            // A concurrent writer holds the row lock; this statement waits, then finds the version changed and updates nothing.
            if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
            {
                throw new SagaConflictException(record.Key,
                    $"Saga {record.Key.SagaType} (correlation ID of {record.Key.CorrelationId.Length} characters) is not at version {expectedVersion}. Reload and retry.");
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> AddQuarantineAsync(QuarantineEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        EnsureOpen();
        var (connection, transaction) = Raw();

        // The statement inserts nothing instead of raising a unique violation when an active record exists for the message, which keeps
        // the transaction usable. The unique index is the guard against two transactions adding the same message at once.
        var command = Db.Command(connection, transaction, _dialect.Counted(_dialect.AddQuarantine))
            .With("id", DbType.String, entry.QuarantineId)
            .With("tenant", DbType.String, entry.Tenant ?? string.Empty)
            .With("consumer", DbType.String, entry.Consumer)
            .With("message_id", DbType.String, entry.MessageId)
            .With("reason", DbType.String, entry.Reason)
            .With("description", DbType.String, entry.Description)
            .With("delivery_count", DbType.Int32, entry.DeliveryCount)
            .With("envelope", DbType.Binary, entry.Envelope)
            .With("payload", DbType.Binary, entry.Payload)
            .WithTime("now", _time.GetUtcNow());
        await using (command.ConfigureAwait(false))
        {
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<QuarantineRecord>> ListQuarantineAsync(QuarantineQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        EnsureOpen();
        ArgumentOutOfRangeException.ThrowIfLessThan(query.MaxRecords, 1, nameof(query));
        var (connection, transaction) = Raw();
        var command = Db.Command(connection, transaction, _dialect.ListQuarantine)
            .With("consumer", DbType.String, query.Consumer)
            .With("reason", DbType.String, query.Reason)
            .With("tenant", DbType.String, query.Tenant)
            .With("status", DbType.Int16, query.Status is { } status ? (short)status : null)
            .With("max", DbType.Int32, query.MaxRecords)
            .With("content", DbType.Boolean, query.IncludeEnvelopeAndPayload);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                var records = new List<QuarantineRecord>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    records.Add(ReadQuarantine(reader));
                }

                return records;
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<QuarantineRecord?> GetQuarantineAsync(string quarantineId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(quarantineId);
        EnsureOpen();
        var (connection, transaction) = Raw();
        var command = Db.Command(connection, transaction, _dialect.GetQuarantine).With("id", DbType.String, quarantineId);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadQuarantine(reader) : null;
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> ResolveQuarantineAsync(string quarantineId, QuarantineStatus status, string resolvedBy, string? note, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(quarantineId);
        ArgumentException.ThrowIfNullOrEmpty(resolvedBy);
        if (status == QuarantineStatus.Active)
        {
            throw new ArgumentException("A quarantine record is resolved as Replayed or Discarded, never back to Active.", nameof(status));
        }

        EnsureOpen();
        var (connection, transaction) = Raw();

        // A concurrent resolve holds the row lock; this statement waits, then finds the status changed and updates nothing.
        var command = Db.Command(connection, transaction, _dialect.Counted(_dialect.ResolveQuarantine))
            .With("id", DbType.String, quarantineId)
            .With("status", DbType.Int16, (short)status)
            .WithTime("now", _time.GetUtcNow())
            .With("by", DbType.String, resolvedBy)
            .With("note", DbType.String, note);
        await using (command.ConfigureAwait(false))
        {
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
    }

    /// <inheritdoc />
    /// <remarks>On SQL Server the wait for another transaction that holds the key ends with an error after 30 seconds.</remarks>
    public async ValueTask<ReceiptClaim> ClaimReceiptAsync(ReceiptKey key, byte[] requestHash, TimeSpan retention, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requestHash);
        EnsureOpen();
        var now = _time.GetUtcNow();
        var (connection, transaction) = Raw();
        var claim = ReceiptKeyCommand(connection, transaction, _dialect.Counted(_dialect.ClaimReceipt), key)
            .With("hash", DbType.Binary, requestHash)
            .WithTime("expires", now + retention)
            .WithTime("now", now);
        await using (claim.ConfigureAwait(false))
        {
            if (await ExecuteWaitingAsync(claim, ct).ConfigureAwait(false) == 1)
            {
                _claimedReceipts.Add(key with { Tenant = key.Tenant ?? string.Empty });
                return new ReceiptClaim(ReceiptOutcome.Claimed, null);
            }
        }

        var read = ReceiptKeyCommand(connection, transaction, _dialect.ReadReceipt, key);
        await using (read.ConfigureAwait(false))
        {
            var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidOperationException($"Receipt {Describe(key)} disappeared between the claim and the read. Retry the request.");
                }

                if (!reader.GetFieldValue<byte[]>(0).AsSpan().SequenceEqual(requestHash))
                {
                    return new ReceiptClaim(ReceiptOutcome.RequestMismatch, null);
                }

                return reader.IsDBNull(1)
                    ? throw new InvalidOperationException($"Receipt {Describe(key)} has no result. Either this transaction already claimed it and has not called CompleteReceiptAsync, or the transaction that claimed it committed without calling it. Call CompleteReceiptAsync before the claiming transaction commits.")
                    : new ReceiptClaim(ReceiptOutcome.Replay, reader.GetFieldValue<byte[]>(1));
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask CompleteReceiptAsync(ReceiptKey key, byte[] result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        EnsureOpen();
        if (!_claimedReceipts.Contains(key with { Tenant = key.Tenant ?? string.Empty }))
        {
            throw new InvalidOperationException($"This transaction did not claim a receipt {Describe(key)}. Call ClaimReceiptAsync first.");
        }

        var (connection, transaction) = Raw();
        var command = ReceiptKeyCommand(connection, transaction, _dialect.CompleteReceipt, key).With("result", DbType.Binary, result);
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask<int> PurgeReceiptsAsync(int maxRecords, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        EnsureOpen();
        var (connection, transaction) = Raw();
        var command = Db.Command(connection, transaction, _dialect.Counted(_dialect.DeleteExpiredReceipts))
            .WithTime("now", _time.GetUtcNow())
            .With("max", DbType.Int32, maxRecords);
        await using (command.ConfigureAwait(false))
        {
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask<RecurringRecord> SyncRecurringAsync(string name, string schedule, DateTimeOffset firstDue, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(schedule);
        EnsureOpen();
        var (connection, transaction) = Raw();
        var sync = Db.Command(connection, transaction, _dialect.SyncRecurring)
            .With("name", DbType.String, name)
            .With("schedule", DbType.String, schedule)
            .WithTime("due", firstDue);
        await using (sync.ConfigureAwait(false))
        {
            await sync.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var read = Db.Command(connection, transaction, _dialect.ReadRecurring).With("name", DbType.String, name);
        await using (read.ConfigureAwait(false))
        {
            return (await ReadRecurringAsync(read, ct).ConfigureAwait(false))[0];
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<RecurringRecord>> ListDueRecurringAsync(int maxRecords, CancellationToken ct) =>
        await ListDueAsync(ReadOnlyMemory<string>.Empty, maxRecords, ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<RecurringRecord>> ListDueRecurringAsync(IReadOnlyCollection<string> names, int maxRecords, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(names);
        var all = names.ToArray();
        var due = new List<RecurringRecord>();
        foreach (var (start, count) in StoreDialect.Chunks(all.Length))
        {
            due.AddRange(await ListDueAsync(all.AsMemory(start, count), maxRecords, ct).ConfigureAwait(false));
        }

        return all.Length <= StoreDialect.MaxIdsPerStatement
            ? due
            : [.. due.OrderBy(r => r.NextDue).ThenBy(r => r.Name, StringComparer.Ordinal).Take(maxRecords)];
    }

    /// <inheritdoc />
    public async ValueTask<bool> AdvanceRecurringAsync(string name, int expectedVersion, DateTimeOffset nextDue, DateTimeOffset firedDue, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        EnsureOpen();
        var (connection, transaction) = Raw();

        // A concurrent advance holds the row lock; this statement waits, then finds the version changed and updates nothing.
        var command = Db.Command(connection, transaction, _dialect.Counted(_dialect.AdvanceRecurring))
            .With("name", DbType.String, name)
            .With("expected", DbType.Int32, expectedVersion)
            .WithTime("next", nextDue)
            .WithTime("fired", firedDue);
        await using (command.ConfigureAwait(false))
        {
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
    }

    internal async ValueTask<bool> RemoveClaimedAsync(long sequence, long fence, CancellationToken ct)
    {
        EnsureOpen();
        var (connection, transaction) = Raw();
        var command = Db.Command(connection, transaction, _dialect.Counted(_dialect.RemoveClaimed))
            .With("sequence", DbType.Int64, sequence)
            .With("fence", DbType.Int64, fence);
        await using (command.ConfigureAwait(false))
        {
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
    }

    internal async ValueTask<bool> OutboxHoldsAsync(string? tenant, string messageId, CancellationToken ct)
    {
        EnsureOpen();
        var (connection, transaction) = Raw();
        var command = Db.Command(connection, transaction, _dialect.OutboxHolds)
            .With("tenant", DbType.String, tenant ?? string.Empty)
            .With("message_id", DbType.String, messageId);
        await using (command.ConfigureAwait(false))
        {
            return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
        }
    }

    // SqlClient reports a command it cancelled as a SqlException. A caller that limits its wait looks for the cancellation.
    private static async Task<int> ExecuteWaitingAsync(DbCommand command, CancellationToken ct)
    {
        try
        {
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (DbException ex) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, ct);
        }
    }

    private async Task<List<RecurringRecord>> ListDueAsync(ReadOnlyMemory<string> names, int maxRecords, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        EnsureOpen();
        var (connection, transaction) = Raw();
        var command = Db.Command(connection, transaction, _dialect.ListDueRecurring(names.Length))
            .WithTime("now", _time.GetUtcNow())
            .With("max", DbType.Int32, maxRecords);
        for (var i = 0; i < names.Length; i++)
        {
            command.With("id" + i.ToString(CultureInfo.InvariantCulture), DbType.String, names.Span[i]);
        }

        await using (command.ConfigureAwait(false))
        {
            return await ReadRecurringAsync(command, ct).ConfigureAwait(false);
        }
    }

    // The column order is StoreDialect.RecurringColumns.
    private static async Task<List<RecurringRecord>> ReadRecurringAsync(DbCommand command, CancellationToken ct)
    {
        var rows = new List<RecurringRecord>();
        var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add(new RecurringRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetFieldValue<DateTimeOffset>(2),
                    reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
                    reader.GetInt32(4)));
            }
        }

        return rows;
    }

    // The column order is StoreDialect.QuarantineColumns.
    private static QuarantineRecord ReadQuarantine(DbDataReader reader)
    {
        var tenant = reader.GetString(1);
        var entry = new QuarantineEntry
        {
            QuarantineId = reader.GetString(0),
            Tenant = tenant.Length == 0 ? null : tenant,
            Consumer = reader.GetString(2),
            MessageId = reader.IsDBNull(3) ? null : reader.GetString(3),
            Reason = reader.GetString(4),
            Description = reader.IsDBNull(5) ? null : reader.GetString(5),
            DeliveryCount = reader.GetInt32(6),
            Envelope = reader.GetFieldValue<byte[]>(7),
            Payload = reader.GetFieldValue<byte[]>(8),
        };
        return new QuarantineRecord(
            entry,
            reader.GetFieldValue<DateTimeOffset>(9),
            (QuarantineStatus)reader.GetInt16(10),
            reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetString(13));
    }

    /// <inheritdoc />
    public async ValueTask CommitAsync(CancellationToken ct)
    {
        EnsureOpen();
        if (_owned is null)
        {
            return;
        }

        _done = true;

        // SQL Server: give the staged rows their sequence as the last statement before COMMIT, under the commit lock.
        if (_pending is { IsEmpty: false } pending)
        {
            var (connection, transaction) = Raw();
            await pending.AssignAsync(connection, transaction, ct).ConfigureAwait(false);
        }

        await _owned.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_owned is null)
        {
            return;
        }

        _done = true;
        try
        {
            await _owned.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (_scope is { } scope)
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static bool IsPendingInsert(EntityEntry<OutboxRow> entry, string tenant, string id) =>
        entry.State == EntityState.Added && entry.Entity.Tenant == tenant && entry.Entity.MessageId == id;

    private static DbCommand ReceiptKeyCommand(DbConnection connection, DbTransaction transaction, string text, ReceiptKey key) =>
        Db.Command(connection, transaction, text)
            .With("tenant", DbType.String, key.Tenant ?? string.Empty)
            .With("scope", DbType.String, key.Scope)
            .With("key", DbType.String, key.Key);

    // Lengths, not values: a key can be a business identifier, and exception text reaches logs.
    private static string Describe(ReceiptKey key) => $"(key of {key.Key.Length} characters, scope of {key.Scope.Length} characters)";

    private static DbCommand SagaKeyCommand(DbConnection connection, DbTransaction transaction, string text, SagaKey key) =>
        Db.Command(connection, transaction, text)
            .With("tenant", DbType.String, key.Tenant ?? string.Empty)
            .With("saga_type", DbType.String, key.SagaType)
            .With("correlation_id", DbType.String, key.CorrelationId);

    private static void AddSagaValues(DbCommand command, SagaRecord record) =>
        command
            .With("id", DbType.String, MessageIds.ToKey(record.Id))
            .With("status", DbType.Int16, (short)record.Status)
            .With("state_schema_version", DbType.Int32, record.StateSchemaVersion)
            .With("state", DbType.Binary, record.State)
            .With("recent", DbType.String, MessageIds.Pack(record.RecentMessageIds))
            .With("timeout_id", DbType.String, record.TimeoutId)
            .With("timeout_generation", DbType.Int32, record.TimeoutGeneration)
            .WithTime("completed_at", record.CompletedAt)
            .WithTime("purge_after", record.PurgeAfter);

    private void EnsureOpen()
    {
        if (_done)
        {
            throw new InvalidOperationException("The transaction has ended. Begin a new one.");
        }
    }

    // The connection and database transaction that immediate statements run in. For a joined context they are whatever the
    // application began; without one, a statement would autocommit and stop being atomic with the application's writes.
    private (DbConnection Connection, DbTransaction Transaction) Raw()
    {
        var current = _owned ?? Context.Database.CurrentTransaction
            ?? throw new InvalidOperationException("This store operation runs SQL at once, so it needs a database transaction that is already open. It applies to recording an inbox entry, writing a saga or a quarantine record, claiming an idempotency receipt, advancing a recurring schedule, and cancelling a message that was already saved. Begin a transaction with context.Database.BeginTransactionAsync() before calling it, or use the store's own BeginTransactionAsync().");
        return (Context.Database.GetDbConnection(), current.GetDbTransaction());
    }
}
