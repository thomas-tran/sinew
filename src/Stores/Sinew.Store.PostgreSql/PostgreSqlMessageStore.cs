using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;
using Sinew.Messaging;

namespace Sinew.Store.PostgreSql;

/// <summary>Settings for <see cref="PostgreSqlMessageStore"/>.</summary>
public sealed class PostgreSqlStoreOptions
{
    /// <summary>The schema that holds the tables. Must be a plain identifier.</summary>
    public string Schema { get; set; } = PostgreSqlSchema.DefaultSchema;
}

/// <summary>
/// The message store on PostgreSQL. Outbox rows, inbox records and saga state are written in the same database transaction as
/// the caller's business data. Relay workers claim rows with <c>FOR UPDATE SKIP LOCKED</c>, so two workers never block each
/// other and never claim the same row. Every time-dependent decision uses the <see cref="TimeProvider"/> the store was
/// created with, passed to PostgreSQL as a parameter.
/// </summary>
public sealed class PostgreSqlMessageStore : IMessageStore, ILeaseStore, IRetentionStore, IOutboxBacklogStore, IStoreClock, IOutboxQuarantineStore
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _time;
    private readonly Sql _sql;

    /// <summary>Creates a store. Call <see cref="PostgreSqlSchema.EnsureAsync"/> once at start to create the tables.</summary>
    /// <param name="dataSource">The database.</param>
    /// <param name="time">The clock.</param>
    /// <param name="options">Settings; defaults when <see langword="null"/>.</param>
    public PostgreSqlMessageStore(NpgsqlDataSource dataSource, TimeProvider time, PostgreSqlStoreOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(time);
        _dataSource = dataSource;
        _time = time;
        _sql = new Sql(PostgreSqlSchema.Quote(options?.Schema ?? PostgreSqlSchema.DefaultSchema));
    }

    /// <inheritdoc />
    public ILeaseStore Leases => this;

    /// <inheritdoc />
    public async ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct) => await BeginOwnedAsync(ct).ConfigureAwait(false);

    private async ValueTask<PostgreSqlStoreTransaction> BeginOwnedAsync(CancellationToken ct)
    {
        var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            return new PostgreSqlStoreTransaction(_sql, _time, connection, transaction, ownsTransaction: true);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Joins a transaction the application already started, so staged messages commit with its business data. The caller commits
    /// and disposes the connection and transaction; disposing the returned object does nothing, and
    /// <see cref="IStoreTransaction.CommitAsync"/> on it does not commit.
    /// </summary>
    /// <param name="connection">The connection that runs the transaction.</param>
    /// <param name="transaction">The transaction.</param>
    /// <returns>A transaction view over the caller's transaction.</returns>
    public IStoreTransaction Join(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        return new PostgreSqlStoreTransaction(_sql, _time, connection, transaction, ownsTransaction: false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var now = _time.GetUtcNow();

        // The claim is an UPDATE ... RETURNING. On its own it commits before the rows are read, and a row that cannot be read (one
        // without a sequence) would stay claimed until the claim expires. In a transaction, a throw undoes the claim.
        var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var rows = await ClaimInAsync(connection, transaction, claim, now, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return rows;
            }
        }
    }

    private async Task<IReadOnlyList<ClaimedOutboxMessage>> ClaimInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OutboxClaim claim, DateTimeOffset now, CancellationToken ct)
    {
        using var command = new NpgsqlCommand(_sql.Claim, connection, transaction);
        command.Parameters.AddWithValue("shard", claim.Shard);
        command.Parameters.AddWithValue("owner", claim.Owner);
        command.Parameters.AddWithValue("fence", claim.Fence);
        command.Parameters.AddWithValue("batch", claim.BatchSize);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("until", now + claim.ClaimTtl);

        var rows = new List<ClaimedOutboxMessage>();
        var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                // A committed row always has a sequence. Null means the sequence trigger was disabled (for example by
                // session_replication_role = replica), and sending such a row would break ordering, so stop loudly.
                if (reader.IsDBNull(12))
                {
                    throw new InvalidOperationException($"Outbox row {reader.GetString(0)} has no sequence. The outbox_assign_sequence trigger on the outbox table must be enabled in every session that stages messages; re-enable it and assign sequences to the rows that lack one.");
                }

                rows.Add(new ClaimedOutboxMessage(
                    new OutboxMessage
                    {
                        MessageId = reader.GetString(0),
                        Tenant = reader.GetString(1) is { Length: > 0 } tenant ? tenant : null,
                        MessageType = reader.GetString(2),
                        ContractVersion = reader.GetInt32(3),
                        Destination = reader.GetString(4),
                        Topic = reader.IsDBNull(5) ? null : reader.GetString(5),
                        OrderingKey = reader.IsDBNull(6) ? null : reader.GetString(6),
                        Shard = reader.GetInt32(7),
                        Envelope = reader.GetFieldValue<byte[]>(8),
                        Payload = reader.GetFieldValue<byte[]>(9),
                        PayloadHash = reader.GetFieldValue<byte[]>(10),
                        DueAt = reader.GetFieldValue<DateTimeOffset>(11),
                    },
                    reader.GetInt64(12),
                    reader.GetInt32(13)));
            }
        }

        // UPDATE ... RETURNING does not promise an order, and the relay sends in sequence order, which is commit order.
        rows.Sort(static (a, b) => a.Sequence.CompareTo(b.Sequence));
        return rows;
    }

    /// <inheritdoc />
    public async ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        if (messageIds.Count == 0)
        {
            return 0;
        }

        using var command = _dataSource.CreateCommand(_sql.MarkSent);
        command.Parameters.Add(new NpgsqlParameter { ParameterName = "ids", NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = ToArray(messageIds) });
        command.Parameters.AddWithValue("fence", fence);
        command.Parameters.AddWithValue("now", _time.GetUtcNow());
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        if (messageIds.Count == 0)
        {
            return 0;
        }

        using var command = _dataSource.CreateCommand(_sql.Release);
        command.Parameters.Add(new NpgsqlParameter { ParameterName = "ids", NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = ToArray(messageIds) });
        command.Parameters.AddWithValue("fence", fence);
        command.Parameters.AddWithValue("now", _time.GetUtcNow());
        command.Parameters.AddWithValue("failure", failure);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> MarkSentAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return 0;
        }

        using var command = _dataSource.CreateCommand(_sql.MarkSentBySequence);
        command.Parameters.Add(Sequences(rows));
        command.Parameters.AddWithValue("fence", fence);
        command.Parameters.AddWithValue("now", _time.GetUtcNow());
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, string failure, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return 0;
        }

        using var command = _dataSource.CreateCommand(_sql.ReleaseBySequence);
        command.Parameters.Add(Sequences(rows));
        command.Parameters.AddWithValue("fence", fence);
        command.Parameters.AddWithValue("now", _time.GetUtcNow());
        command.Parameters.AddWithValue("failure", failure);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        using var command = _dataSource.CreateCommand(_sql.PurgeSagas);
        command.Parameters.AddWithValue("now", _time.GetUtcNow());
        command.Parameters.AddWithValue("max", maxRecords);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteSentOutboxAsync(TimeSpan minAge, int maxRows, CancellationToken ct) =>
        DeleteOlderThanAsync(_sql.DeleteSentOutbox, minAge, maxRows, ct);

    /// <inheritdoc />
    public ValueTask<int> DeleteInboxAsync(TimeSpan minAge, int maxRows, CancellationToken ct) =>
        DeleteOlderThanAsync(_sql.DeleteInbox, minAge, maxRows, ct);

    /// <inheritdoc />
    public ValueTask<int> DeleteResolvedQuarantineAsync(TimeSpan minAge, int maxRows, CancellationToken ct) =>
        DeleteOlderThanAsync(_sql.DeleteResolvedQuarantine, minAge, maxRows, ct);

    /// <inheritdoc />
    public async ValueTask<int> DeleteExpiredReceiptsAsync(int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);
        using var command = _dataSource.CreateCommand(_sql.DeleteExpiredReceipts);
        command.Parameters.AddWithValue("now", _time.GetUtcNow());
        command.Parameters.AddWithValue("max", maxRows);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<DateTimeOffset> GetStoreTimeAsync(CancellationToken ct)
    {
        using var command = _dataSource.CreateCommand("SELECT clock_timestamp()");
        var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);
            return reader.GetFieldValue<DateTimeOffset>(0);
        }
    }

    /// <inheritdoc />
    public async ValueTask<OutboxBacklog> GetOutboxBacklogAsync(CancellationToken ct)
    {
        using var command = _dataSource.CreateCommand(_sql.OutboxBacklog);
        command.Parameters.AddWithValue("now", _time.GetUtcNow());
        var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);
            return new OutboxBacklog(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1));
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> QuarantineOutboxAsync(ClaimedOutboxMessage row, long fence, QuarantineEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(entry);
        var transaction = await BeginOwnedAsync(ct).ConfigureAwait(false);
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
        var transaction = await BeginOwnedAsync(ct).ConfigureAwait(false);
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

    // The cutoff is computed here, from the store's clock, and passed as a parameter, like every other time decision of the store.
    // A row is deleted only when strictly older than the cutoff, so a row exactly at the age is kept.
    private async ValueTask<int> DeleteOlderThanAsync(string statement, TimeSpan minAge, int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(minAge, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);
        using var command = _dataSource.CreateCommand(statement);
        command.Parameters.AddWithValue("cutoff", _time.GetUtcNow() - minAge);
        command.Parameters.AddWithValue("max", maxRows);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<Lease?> TryAcquireAsync(string resource, string owner, TimeSpan ttl, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(resource);
        ArgumentException.ThrowIfNullOrEmpty(owner);
        var now = _time.GetUtcNow();
        using var command = _dataSource.CreateCommand(_sql.AcquireLease);
        command.Parameters.AddWithValue("resource", resource);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("expires", now + ttl);
        command.Parameters.AddWithValue("now", now);
        var fence = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return fence is long token ? new Lease(resource, owner, token, now + ttl) : null;
    }

    /// <inheritdoc />
    public async ValueTask<Lease?> RenewAsync(Lease lease, TimeSpan ttl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var now = _time.GetUtcNow();
        using var command = _dataSource.CreateCommand(_sql.RenewLease);
        command.Parameters.AddWithValue("resource", lease.Resource);
        command.Parameters.AddWithValue("owner", lease.Owner);
        command.Parameters.AddWithValue("fence", lease.FencingToken);
        command.Parameters.AddWithValue("expires", now + ttl);
        command.Parameters.AddWithValue("now", now);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1
            ? lease with { ExpiresAt = now + ttl }
            : null;
    }

    /// <inheritdoc />
    public async ValueTask ReleaseAsync(Lease lease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        using var command = _dataSource.CreateCommand(_sql.ReleaseLease);
        command.Parameters.AddWithValue("resource", lease.Resource);
        command.Parameters.AddWithValue("owner", lease.Owner);
        command.Parameters.AddWithValue("fence", lease.FencingToken);
        command.Parameters.AddWithValue("now", _time.GetUtcNow());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static NpgsqlParameter Sequences(IReadOnlyList<ClaimedOutboxMessage> rows)
    {
        var sequences = new long[rows.Count];
        for (var i = 0; i < sequences.Length; i++)
        {
            sequences[i] = rows[i].Sequence;
        }

        return new NpgsqlParameter { ParameterName = "sequences", NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = sequences };
    }

    private static string[] ToArray(IReadOnlyList<string> ids)
    {
        var array = new string[ids.Count];
        for (var i = 0; i < array.Length; i++)
        {
            array[i] = ids[i];
        }

        return array;
    }
}

/// <summary>The SQL text of the store, built once per schema. The schema name is validated and quoted, so it is safe to place in the text; every value is a parameter.</summary>
internal sealed class Sql
{
    public Sql(string schema)
    {
        Claim = $"""
            WITH due AS (
                SELECT tenant, message_id FROM {schema}.outbox
                WHERE status = 0 AND shard = @shard AND due_at <= @now
                  AND (claim_fence IS NULL OR claim_fence < @fence OR claim_until <= @now)
                ORDER BY sequence NULLS LAST
                LIMIT @batch
                FOR UPDATE SKIP LOCKED)
            UPDATE {schema}.outbox o
            SET claim_owner = @owner, claim_fence = @fence, claim_until = @until
            FROM due
            WHERE o.tenant = due.tenant AND o.message_id = due.message_id
            RETURNING o.message_id, o.tenant, o.message_type, o.contract_version, o.destination, o.topic, o.ordering_key,
                      o.shard, o.envelope, o.payload, o.payload_hash, o.due_at, o.sequence, o.attempts
            """;
        MarkSent = $"UPDATE {schema}.outbox SET status = 1, claim_until = NULL, sent_at = @now WHERE message_id = ANY(@ids) AND claim_fence = @fence AND status = 0";
        Release = $"UPDATE {schema}.outbox SET claim_until = @now, attempts = attempts + 1, last_error = @failure WHERE message_id = ANY(@ids) AND claim_fence = @fence AND status = 0";
        MarkSentBySequence = $"UPDATE {schema}.outbox SET status = 1, claim_until = NULL, sent_at = @now WHERE sequence = ANY(@sequences) AND claim_fence = @fence AND status = 0";
        ReleaseBySequence = $"UPDATE {schema}.outbox SET claim_until = @now, attempts = attempts + 1, last_error = @failure WHERE sequence = ANY(@sequences) AND claim_fence = @fence AND status = 0";
        Stage = $"""
            INSERT INTO {schema}.outbox (message_id, tenant, message_type, contract_version, destination, topic, ordering_key, shard, envelope, payload, payload_hash, due_at)
            VALUES (@message_id, @tenant, @message_type, @contract_version, @destination, @topic, @ordering_key, @shard, @envelope, @payload, @payload_hash, @due_at)
            """;
        CancelStaged = $"DELETE FROM {schema}.outbox WHERE message_id = @message_id AND tenant = @tenant AND status = 0 AND claim_fence IS NULL";
        RemoveClaimed = $"DELETE FROM {schema}.outbox WHERE sequence = @sequence AND claim_fence = @fence AND status = 0";
        OutboxHolds = $"SELECT 1 FROM {schema}.outbox WHERE tenant = @tenant AND message_id = @message_id";
        RecordInbox = $"INSERT INTO {schema}.inbox (tenant, consumer, message_id, payload_hash, handled_at) VALUES (@tenant, @consumer, @message_id, @hash, @now) ON CONFLICT DO NOTHING";
        ReadInbox = $"SELECT payload_hash FROM {schema}.inbox WHERE tenant = @tenant AND consumer = @consumer AND message_id = @message_id";
        ReplaceInboxHash = $"UPDATE {schema}.inbox SET payload_hash = @hash WHERE tenant = @tenant AND consumer = @consumer AND message_id = @message_id";
        LoadSaga = $"""
            SELECT id, version, status, state_schema_version, state, recent_message_ids, timeout_id, timeout_generation, completed_at, purge_after
            FROM {schema}.saga WHERE tenant = @tenant AND saga_type = @saga_type AND correlation_id = @correlation_id
            """;
        InsertSaga = $"""
            INSERT INTO {schema}.saga (tenant, saga_type, correlation_id, id, version, status, state_schema_version, state, recent_message_ids, timeout_id, timeout_generation, completed_at, purge_after)
            VALUES (@tenant, @saga_type, @correlation_id, @id, 0, @status, @state_schema_version, @state, @recent, @timeout_id, @timeout_generation, @completed_at, @purge_after)
            ON CONFLICT DO NOTHING
            """;
        UpdateSaga = $"""
            UPDATE {schema}.saga
            SET version = @expected + 1, status = @status, state_schema_version = @state_schema_version, state = @state, recent_message_ids = @recent,
                timeout_id = @timeout_id, timeout_generation = @timeout_generation, completed_at = @completed_at, purge_after = @purge_after
            WHERE tenant = @tenant AND saga_type = @saga_type AND correlation_id = @correlation_id AND version = @expected
            """;
        PurgeSagas = $"""
            DELETE FROM {schema}.saga WHERE (tenant, saga_type, correlation_id) IN (
                SELECT tenant, saga_type, correlation_id FROM {schema}.saga WHERE status = 1 AND purge_after <= @now LIMIT @max)
            """;
        ClaimReceipt = $"""
            INSERT INTO {schema}.receipt AS r (tenant, scope, key, request_hash, expires_at) VALUES (@tenant, @scope, @key, @hash, @expires)
            ON CONFLICT (tenant, scope, key) DO UPDATE SET request_hash = EXCLUDED.request_hash, result = NULL, expires_at = EXCLUDED.expires_at
            WHERE r.expires_at <= @now
            """;
        ReadReceipt = $"SELECT request_hash, result FROM {schema}.receipt WHERE tenant = @tenant AND scope = @scope AND key = @key";
        CompleteReceipt = $"UPDATE {schema}.receipt SET result = @result WHERE tenant = @tenant AND scope = @scope AND key = @key";
        PurgeReceipts = $"""
            DELETE FROM {schema}.receipt WHERE (tenant, scope, key) IN (
                SELECT tenant, scope, key FROM {schema}.receipt WHERE expires_at <= @now LIMIT @max)
            """;
        AddQuarantine = $"""
            INSERT INTO {schema}.quarantine (quarantine_id, tenant, consumer, message_id, reason, description, delivery_count, envelope, payload, quarantined_at, status)
            VALUES (@id, @tenant, @consumer, @message_id, @reason, @description, @delivery_count, @envelope, @payload, @now, 0)
            ON CONFLICT (tenant, consumer, message_id) WHERE status = 0 AND message_id IS NOT NULL DO NOTHING
            """;
        QuarantineColumns = "quarantine_id, tenant, consumer, message_id, reason, description, delivery_count, envelope, payload, quarantined_at, status, resolved_at, resolved_by, resolution_note";
        GetQuarantine = $"SELECT {QuarantineColumns} FROM {schema}.quarantine WHERE quarantine_id = @id";
        // A listing for display leaves the envelope and payload out (@content false), so up to a thousand records cost no blob reads.
        ListQuarantine = $"""
            SELECT quarantine_id, tenant, consumer, message_id, reason, description, delivery_count, CASE WHEN @content THEN envelope ELSE ''::bytea END, CASE WHEN @content THEN payload ELSE ''::bytea END, quarantined_at, status, resolved_at, resolved_by, resolution_note FROM {schema}.quarantine
            WHERE (@consumer::text IS NULL OR consumer = @consumer) AND (@reason::text IS NULL OR reason = @reason) AND (@tenant::text IS NULL OR tenant = @tenant) AND (@status::smallint IS NULL OR status = @status)
            ORDER BY quarantined_at, quarantine_id LIMIT @max
            """;
        ResolveQuarantine = $"UPDATE {schema}.quarantine SET status = @status, resolved_at = @now, resolved_by = @by, resolution_note = @note WHERE quarantine_id = @id AND status = 0";
        // Retention. FOR UPDATE SKIP LOCKED in the inner select makes two instances take different rows instead of waiting for each other
        // or counting a row twice; the outer delete then removes exactly the rows this statement locked.
        DeleteSentOutbox = $"""
            WITH doomed AS (
                SELECT tenant, message_id FROM {schema}.outbox
                WHERE status = 1 AND COALESCE(sent_at, due_at) < @cutoff
                ORDER BY COALESCE(sent_at, due_at) LIMIT @max
                FOR UPDATE SKIP LOCKED)
            DELETE FROM {schema}.outbox o USING doomed d WHERE o.tenant = d.tenant AND o.message_id = d.message_id
            """;
        DeleteInbox = $"""
            WITH doomed AS (
                SELECT tenant, consumer, message_id FROM {schema}.inbox
                WHERE handled_at < @cutoff
                ORDER BY handled_at LIMIT @max
                FOR UPDATE SKIP LOCKED)
            DELETE FROM {schema}.inbox i USING doomed d WHERE i.tenant = d.tenant AND i.consumer = d.consumer AND i.message_id = d.message_id
            """;
        DeleteResolvedQuarantine = $"""
            WITH doomed AS (
                SELECT quarantine_id FROM {schema}.quarantine
                WHERE status <> 0 AND resolved_at < @cutoff
                ORDER BY resolved_at LIMIT @max
                FOR UPDATE SKIP LOCKED)
            DELETE FROM {schema}.quarantine q USING doomed d WHERE q.quarantine_id = d.quarantine_id
            """;
        DeleteExpiredReceipts = $"""
            WITH doomed AS (
                SELECT tenant, scope, key FROM {schema}.receipt
                WHERE expires_at <= @now
                ORDER BY expires_at LIMIT @max
                FOR UPDATE SKIP LOCKED)
            DELETE FROM {schema}.receipt r USING doomed d WHERE r.tenant = d.tenant AND r.scope = d.scope AND r.key = d.key
            """;
        OutboxBacklog = $"SELECT count(*), min(due_at) FROM {schema}.outbox WHERE status = 0 AND due_at <= @now";
        SyncRecurring = $"""
            INSERT INTO {schema}.recurring AS r (name, schedule, next_due, version) VALUES (@name, @schedule, @due, 0)
            ON CONFLICT (name) DO UPDATE SET schedule = EXCLUDED.schedule, next_due = EXCLUDED.next_due, version = r.version + 1
            WHERE r.schedule <> EXCLUDED.schedule
            """;
        ReadRecurring = $"SELECT name, schedule, next_due, last_fired_due, version FROM {schema}.recurring WHERE name = @name";
        ListDueRecurring = $"SELECT name, schedule, next_due, last_fired_due, version FROM {schema}.recurring WHERE next_due <= @now AND (@names::text[] IS NULL OR name = ANY(@names)) ORDER BY next_due, name LIMIT @max";
        AdvanceRecurring = $"UPDATE {schema}.recurring SET next_due = @next, last_fired_due = @fired, version = version + 1 WHERE name = @name AND version = @expected";
        AcquireLease = $"""
            INSERT INTO {schema}.lease AS l (resource, owner, fence, expires_at) VALUES (@resource, @owner, 1, @expires)
            ON CONFLICT (resource) DO UPDATE SET owner = EXCLUDED.owner, fence = l.fence + 1, expires_at = EXCLUDED.expires_at
            WHERE l.expires_at <= @now
            RETURNING fence
            """;
        RenewLease = $"UPDATE {schema}.lease SET expires_at = @expires WHERE resource = @resource AND owner = @owner AND fence = @fence AND expires_at > @now";
        ReleaseLease = $"UPDATE {schema}.lease SET expires_at = @now WHERE resource = @resource AND owner = @owner AND fence = @fence";
    }

    public string Claim { get; }

    public string MarkSent { get; }

    public string Release { get; }

    public string MarkSentBySequence { get; }

    public string ReleaseBySequence { get; }

    public string Stage { get; }

    public string CancelStaged { get; }

    public string RemoveClaimed { get; }

    public string OutboxHolds { get; }

    public string RecordInbox { get; }

    public string ReadInbox { get; }

    public string ReplaceInboxHash { get; }

    public string LoadSaga { get; }

    public string InsertSaga { get; }

    public string UpdateSaga { get; }

    public string PurgeSagas { get; }

    public string ClaimReceipt { get; }

    public string ReadReceipt { get; }

    public string CompleteReceipt { get; }

    public string PurgeReceipts { get; }

    public string AddQuarantine { get; }

    public string QuarantineColumns { get; }

    public string GetQuarantine { get; }

    public string ListQuarantine { get; }

    public string ResolveQuarantine { get; }

    public string DeleteSentOutbox { get; }

    public string DeleteInbox { get; }

    public string DeleteResolvedQuarantine { get; }

    public string DeleteExpiredReceipts { get; }

    public string OutboxBacklog { get; }

    public string SyncRecurring { get; }

    public string ReadRecurring { get; }

    public string ListDueRecurring { get; }

    public string AdvanceRecurring { get; }

    public string AcquireLease { get; }

    public string RenewLease { get; }

    public string ReleaseLease { get; }
}

/// <summary>A store transaction on one PostgreSQL connection. Exposes the connection and transaction so business writes join it.</summary>
public sealed class PostgreSqlStoreTransaction : IStoreTransaction, IReceiptTransaction, IRecurringTransaction, IQuarantineTransaction
{
    // Receipts this transaction claimed; completing any other key is a programming error.
    private readonly HashSet<ReceiptKey> _claimedReceipts = [];

    private readonly Sql _sql;
    private readonly TimeProvider _time;
    private readonly bool _owns;
    private bool _done;

    internal PostgreSqlStoreTransaction(Sql sql, TimeProvider time, NpgsqlConnection connection, NpgsqlTransaction transaction, bool ownsTransaction)
    {
        _sql = sql;
        _time = time;
        Connection = connection;
        Transaction = transaction;
        _owns = ownsTransaction;
    }

    /// <summary>The connection. Run business statements on it, with <see cref="Transaction"/>, so they commit with the staged messages.</summary>
    public NpgsqlConnection Connection { get; }

    /// <summary>The database transaction.</summary>
    public NpgsqlTransaction Transaction { get; }

    /// <inheritdoc />
    public async ValueTask StageAsync(OutboxMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        using var command = Command(_sql.Stage);
        command.Parameters.AddWithValue("message_id", message.MessageId);
        command.Parameters.AddWithValue("tenant", message.Tenant ?? string.Empty);
        command.Parameters.AddWithValue("message_type", message.MessageType);
        command.Parameters.AddWithValue("contract_version", message.ContractVersion);
        command.Parameters.AddWithValue("destination", message.Destination);
        command.Parameters.Add(Nullable("topic", NpgsqlDbType.Text, message.Topic));
        command.Parameters.Add(Nullable("ordering_key", NpgsqlDbType.Text, message.OrderingKey));
        command.Parameters.AddWithValue("shard", message.Shard);
        command.Parameters.AddWithValue("envelope", message.Envelope);
        command.Parameters.AddWithValue("payload", message.Payload);
        command.Parameters.AddWithValue("payload_hash", message.PayloadHash);
        command.Parameters.AddWithValue("due_at", message.DueAt.ToUniversalTime());
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> CancelStagedAsync(string messageId, string? tenant, CancellationToken ct)
    {
        using var command = Command(_sql.CancelStaged);
        command.Parameters.AddWithValue("message_id", messageId);
        command.Parameters.AddWithValue("tenant", tenant ?? string.Empty);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async ValueTask<InboxOutcome> RecordInboxAsync(InboxEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var tenant = entry.Tenant ?? string.Empty;

        // ON CONFLICT DO NOTHING waits for an in-progress transaction that holds the same key, then reports the outcome:
        // inserted if that transaction rolled back, nothing if it committed.
        using (var insert = Command(_sql.RecordInbox))
        {
            insert.Parameters.AddWithValue("tenant", tenant);
            insert.Parameters.AddWithValue("consumer", entry.Consumer);
            insert.Parameters.AddWithValue("message_id", entry.MessageId);
            insert.Parameters.AddWithValue("hash", entry.PayloadHash);
            insert.Parameters.AddWithValue("now", _time.GetUtcNow());
            if (await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1)
            {
                return InboxOutcome.Recorded;
            }
        }

        using var read = Command(_sql.ReadInbox);
        read.Parameters.AddWithValue("tenant", tenant);
        read.Parameters.AddWithValue("consumer", entry.Consumer);
        read.Parameters.AddWithValue("message_id", entry.MessageId);
        var stored = (byte[]?)await read.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (stored is not null && stored.AsSpan().SequenceEqual(entry.PayloadHash.Span))
        {
            return InboxOutcome.Duplicate;
        }

        if (!entry.ReplaceOnConflict || stored is null)
        {
            return InboxOutcome.IdConflict;
        }

        // Same transaction as the handler: a failed handler rolls the new hash back, so the redelivery is judged against the old one.
        using var replace = Command(_sql.ReplaceInboxHash);
        replace.Parameters.AddWithValue("tenant", tenant);
        replace.Parameters.AddWithValue("consumer", entry.Consumer);
        replace.Parameters.AddWithValue("message_id", entry.MessageId);
        replace.Parameters.AddWithValue("hash", entry.PayloadHash);
        await replace.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return InboxOutcome.Replaced;
    }

    /// <inheritdoc />
    public async ValueTask<SagaRecord?> LoadSagaAsync(SagaKey key, CancellationToken ct)
    {
        using var command = Command(_sql.LoadSaga);
        AddKey(command, key);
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
                Id = reader.GetGuid(0),
                Version = reader.GetInt32(1),
                Status = (SagaStatus)reader.GetInt16(2),
                StateSchemaVersion = reader.GetInt32(3),
                State = reader.GetFieldValue<byte[]>(4),
                RecentMessageIds = reader.GetFieldValue<string[]>(5),
                TimeoutId = reader.IsDBNull(6) ? null : reader.GetString(6),
                TimeoutGeneration = reader.GetInt32(7),
                CompletedAt = reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
                PurgeAfter = reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
            };
        }
    }

    /// <inheritdoc />
    public async ValueTask InsertSagaAsync(SagaRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var command = Command(_sql.InsertSaga);
        AddKey(command, record.Key);
        AddSagaValues(command, record);

        // DO NOTHING instead of a unique violation keeps the transaction usable after a conflict.
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            throw new SagaConflictException(record.Key, $"Saga {record.Key.SagaType} (correlation ID of {record.Key.CorrelationId.Length} characters) already exists.");
        }
    }

    /// <inheritdoc />
    public async ValueTask UpdateSagaAsync(SagaRecord record, int expectedVersion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var command = Command(_sql.UpdateSaga);
        AddKey(command, record.Key);
        AddSagaValues(command, record);
        command.Parameters.AddWithValue("expected", expectedVersion);

        // A concurrent writer holds the row lock; this statement waits, then finds the version changed and updates nothing.
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            throw new SagaConflictException(record.Key,
                $"Saga {record.Key.SagaType} (correlation ID of {record.Key.CorrelationId.Length} characters) is not at version {expectedVersion}. Reload and retry.");
        }
    }

    /// <inheritdoc />
    public async ValueTask<ReceiptClaim> ClaimReceiptAsync(ReceiptKey key, byte[] requestHash, TimeSpan retention, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requestHash);
        var now = _time.GetUtcNow();
        var tenant = key.Tenant ?? string.Empty;

        // ON CONFLICT DO UPDATE waits for an in-progress transaction holding the key, then either replaces an expired receipt
        // (one row: this transaction owns the key) or leaves a live one (no row: read it).
        using (var claim = Command(_sql.ClaimReceipt))
        {
            claim.Parameters.AddWithValue("tenant", tenant);
            claim.Parameters.AddWithValue("scope", key.Scope);
            claim.Parameters.AddWithValue("key", key.Key);
            claim.Parameters.AddWithValue("hash", requestHash);
            claim.Parameters.AddWithValue("expires", now + retention);
            claim.Parameters.AddWithValue("now", now);
            if (await claim.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1)
            {
                _claimedReceipts.Add(key with { Tenant = tenant });
                return new ReceiptClaim(ReceiptOutcome.Claimed, null);
            }
        }

        using var read = Command(_sql.ReadReceipt);
        read.Parameters.AddWithValue("tenant", tenant);
        read.Parameters.AddWithValue("scope", key.Scope);
        read.Parameters.AddWithValue("key", key.Key);
        var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"Receipt (key of {key.Key.Length} characters, scope of {key.Scope.Length} characters) disappeared between the claim and the read. Retry the request.");
            }

            var storedHash = reader.GetFieldValue<byte[]>(0);
            if (storedHash.AsSpan().SequenceEqual(requestHash))
            {
                return reader.IsDBNull(1)
                    ? throw new InvalidOperationException($"Receipt (key of {key.Key.Length} characters, scope of {key.Scope.Length} characters) has no result. Either this transaction already claimed it and has not called CompleteReceiptAsync, or the transaction that claimed it committed without calling it. Call CompleteReceiptAsync before the claiming transaction commits.")
                    : new ReceiptClaim(ReceiptOutcome.Replay, reader.GetFieldValue<byte[]>(1));
            }

            return new ReceiptClaim(ReceiptOutcome.RequestMismatch, null);
        }
    }

    /// <inheritdoc />
    public async ValueTask CompleteReceiptAsync(ReceiptKey key, byte[] result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        var normalized = key with { Tenant = key.Tenant ?? string.Empty };
        if (!_claimedReceipts.Contains(normalized))
        {
            throw new InvalidOperationException($"This transaction did not claim a receipt (key of {key.Key.Length} characters, scope of {key.Scope.Length} characters). Call ClaimReceiptAsync first.");
        }

        // The row is this transaction's own claim, and nobody else can change it before the transaction ends, so a key match is exact.
        using var complete = Command(_sql.CompleteReceipt);
        complete.Parameters.AddWithValue("tenant", normalized.Tenant!);
        complete.Parameters.AddWithValue("scope", key.Scope);
        complete.Parameters.AddWithValue("key", key.Key);
        complete.Parameters.AddWithValue("result", result);
        await complete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> PurgeReceiptsAsync(int maxRecords, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        using var command = Command(_sql.PurgeReceipts);
        command.Parameters.AddWithValue("now", _time.GetUtcNow());
        command.Parameters.AddWithValue("max", maxRecords);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> AddQuarantineAsync(QuarantineEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        // The partial unique index on (tenant, consumer, message_id) for active rows is the duplicate check: a concurrent insert of the
        // same message waits for the first transaction, then does nothing if it committed. A repeated quarantine ID is a programming
        // error and surfaces as the primary key violation.
        using var command = Command(_sql.AddQuarantine);
        command.Parameters.AddWithValue("id", entry.QuarantineId);
        command.Parameters.AddWithValue("tenant", entry.Tenant ?? string.Empty);
        command.Parameters.AddWithValue("consumer", entry.Consumer);
        command.Parameters.Add(Nullable("message_id", NpgsqlDbType.Text, entry.MessageId));
        command.Parameters.AddWithValue("reason", entry.Reason);
        command.Parameters.Add(Nullable("description", NpgsqlDbType.Text, entry.Description));
        command.Parameters.AddWithValue("delivery_count", entry.DeliveryCount);
        command.Parameters.AddWithValue("envelope", entry.Envelope);
        command.Parameters.AddWithValue("payload", entry.Payload);
        command.Parameters.AddWithValue("now", _time.GetUtcNow());
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<QuarantineRecord>> ListQuarantineAsync(QuarantineQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(query.MaxRecords, 1, nameof(query));
        using var command = Command(_sql.ListQuarantine);
        command.Parameters.Add(Nullable("consumer", NpgsqlDbType.Text, query.Consumer));
        command.Parameters.Add(Nullable("reason", NpgsqlDbType.Text, query.Reason));
        command.Parameters.Add(Nullable("tenant", NpgsqlDbType.Text, query.Tenant));
        command.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Smallint) { Value = query.Status is { } status ? (object)(short)status : DBNull.Value });
        command.Parameters.AddWithValue("max", query.MaxRecords);
        command.Parameters.AddWithValue("content", query.IncludeEnvelopeAndPayload);
        var records = new List<QuarantineRecord>();
        var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                records.Add(ReadQuarantine(reader));
            }
        }

        return records;
    }

    /// <inheritdoc />
    public async ValueTask<QuarantineRecord?> GetQuarantineAsync(string quarantineId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(quarantineId);
        using var command = Command(_sql.GetQuarantine);
        command.Parameters.AddWithValue("id", quarantineId);
        var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadQuarantine(reader) : null;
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

        // A concurrent resolve holds the row lock; this statement waits, then finds the status changed and updates nothing.
        using var command = Command(_sql.ResolveQuarantine);
        command.Parameters.AddWithValue("id", quarantineId);
        command.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Smallint) { Value = (short)status });
        command.Parameters.AddWithValue("now", _time.GetUtcNow());
        command.Parameters.AddWithValue("by", resolvedBy);
        command.Parameters.Add(Nullable("note", NpgsqlDbType.Text, note));
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    internal async ValueTask<bool> RemoveClaimedAsync(long sequence, long fence, CancellationToken ct)
    {
        using var command = Command(_sql.RemoveClaimed);
        command.Parameters.AddWithValue("sequence", sequence);
        command.Parameters.AddWithValue("fence", fence);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    internal async ValueTask<bool> OutboxHoldsAsync(string? tenant, string messageId, CancellationToken ct)
    {
        using var command = Command(_sql.OutboxHolds);
        command.Parameters.AddWithValue("tenant", tenant ?? string.Empty);
        command.Parameters.AddWithValue("message_id", messageId);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    private static QuarantineRecord ReadQuarantine(NpgsqlDataReader reader)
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
    public async ValueTask<RecurringRecord> SyncRecurringAsync(string name, string schedule, DateTimeOffset firstDue, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(schedule);
        using (var upsert = Command(_sql.SyncRecurring))
        {
            upsert.Parameters.AddWithValue("name", name);
            upsert.Parameters.AddWithValue("schedule", schedule);
            upsert.Parameters.AddWithValue("due", firstDue.ToUniversalTime());
            await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        using var read = Command(_sql.ReadRecurring);
        read.Parameters.AddWithValue("name", name);
        var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);
            return ReadRecurring(reader);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RecurringRecord>> ListDueRecurringAsync(int maxRecords, CancellationToken ct) => ListDueAsync(null, maxRecords, ct);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RecurringRecord>> ListDueRecurringAsync(IReadOnlyCollection<string> names, int maxRecords, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(names);
        return ListDueAsync(names.ToArray(), maxRecords, ct);
    }

    private async ValueTask<IReadOnlyList<RecurringRecord>> ListDueAsync(string[]? names, int maxRecords, CancellationToken ct)
    {
        using var command = Command(_sql.ListDueRecurring);
        command.Parameters.AddWithValue("now", _time.GetUtcNow());
        command.Parameters.AddWithValue("max", maxRecords);
        command.Parameters.Add(new NpgsqlParameter { ParameterName = "names", NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = (object?)names ?? DBNull.Value });
        var rows = new List<RecurringRecord>();
        var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add(ReadRecurring(reader));
            }
        }

        return rows;
    }

    /// <inheritdoc />
    public async ValueTask<bool> AdvanceRecurringAsync(string name, int expectedVersion, DateTimeOffset nextDue, DateTimeOffset firedDue, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        // A concurrent advance holds the row lock; this statement waits, then finds the version changed and updates nothing.
        using var command = Command(_sql.AdvanceRecurring);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("expected", expectedVersion);
        command.Parameters.AddWithValue("next", nextDue.ToUniversalTime());
        command.Parameters.AddWithValue("fired", firedDue.ToUniversalTime());
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    private static RecurringRecord ReadRecurring(NpgsqlDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetFieldValue<DateTimeOffset>(2),
        reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
        reader.GetInt32(4));

    /// <inheritdoc />
    public async ValueTask CommitAsync(CancellationToken ct)
    {
        if (_done)
        {
            throw new InvalidOperationException("The transaction has ended. Begin a new one.");
        }

        if (!_owns)
        {
            return;
        }

        _done = true;
        await Transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (!_owns)
        {
            return;
        }

        _done = true;
        try
        {
            await Transaction.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static NpgsqlParameter Nullable(string name, NpgsqlDbType type, object? value) =>
        new() { ParameterName = name, NpgsqlDbType = type, Value = value ?? DBNull.Value };

    private static void AddKey(NpgsqlCommand command, SagaKey key)
    {
        command.Parameters.AddWithValue("tenant", key.Tenant ?? string.Empty);
        command.Parameters.AddWithValue("saga_type", key.SagaType);
        command.Parameters.AddWithValue("correlation_id", key.CorrelationId);
    }

    private static void AddSagaValues(NpgsqlCommand command, SagaRecord record)
    {
        var recent = new string[record.RecentMessageIds.Count];
        for (var i = 0; i < recent.Length; i++)
        {
            recent[i] = record.RecentMessageIds[i];
        }

        command.Parameters.AddWithValue("id", record.Id);
        command.Parameters.Add(new NpgsqlParameter { ParameterName = "status", NpgsqlDbType = NpgsqlDbType.Smallint, Value = (short)record.Status });
        command.Parameters.AddWithValue("state_schema_version", record.StateSchemaVersion);
        command.Parameters.AddWithValue("state", record.State);
        command.Parameters.Add(new NpgsqlParameter { ParameterName = "recent", NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = recent });
        command.Parameters.Add(Nullable("timeout_id", NpgsqlDbType.Text, record.TimeoutId));
        command.Parameters.AddWithValue("timeout_generation", record.TimeoutGeneration);
        command.Parameters.Add(Nullable("completed_at", NpgsqlDbType.TimestampTz, record.CompletedAt?.ToUniversalTime()));
        command.Parameters.Add(Nullable("purge_after", NpgsqlDbType.TimestampTz, record.PurgeAfter?.ToUniversalTime()));
    }

    private NpgsqlCommand Command(string text)
    {
        if (_done)
        {
            throw new InvalidOperationException("The transaction has ended. Begin a new one.");
        }

        return new NpgsqlCommand(text, Connection, Transaction);
    }
}
