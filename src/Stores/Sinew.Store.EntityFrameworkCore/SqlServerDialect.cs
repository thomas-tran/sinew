using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging;

namespace Sinew.Store.EntityFrameworkCore;

/// <summary>
/// SQL Server and Azure SQL. Claims use <c>UPDLOCK, READPAST, ROWLOCK</c>. SQL Server has no deferred trigger, so outbox sequences are
/// assigned by a step the client runs just before COMMIT (see <see cref="PendingSequence"/>): it takes an exclusive application
/// lock that lasts until the commit completes, draws the sequence values and updates the transaction's rows. A claim takes the same
/// lock in shared mode for the length of its statement, so it never reads while a commit is in flight. Reasoning and limits are in
/// ADR M4.
/// </summary>
internal sealed class SqlServerDialect : StoreDialect
{
    // How long a stager waits for the commit lock and a claim waits for in-flight commits. A holder keeps it for one commit, so
    // waiting this long means something is wrong, and failing is better than hanging a request.
    public const int LockTimeoutMilliseconds = 30_000;

    // Three parameters per key plus a few fixed ones: well under SQL Server's limit of 2,100 parameters per command.
    public const int AssignChunkSize = 500;

    // Strings that identify keys and are compared for equality use a binary collation so 'Order-1' and 'order-1' are different
    // keys, as they are on PostgreSQL. The default collation of most SQL Server databases is case-insensitive.
    private const string Bin = "COLLATE Latin1_General_100_BIN2";

    public SqlServerDialect(string schema)
        : base(schema, "[" + schema + "]")
    {
        LockName = "sinew-outbox:" + schema;
        SequenceName = $"{S}.outbox_sequence";
        RecordInbox = $"""
            {KeyLock("inbox", "CONCAT(@tenant, N'|', @consumer, N'|', @message_id)")}
            INSERT INTO {S}.inbox (tenant, consumer, message_id, payload_hash, handled_at)
            SELECT @tenant, @consumer, @message_id, @hash, @now
            WHERE NOT EXISTS (SELECT 1 FROM {S}.inbox WHERE tenant = @tenant AND consumer = @consumer AND message_id = @message_id)
            """;
        InsertSaga = $"""
            {KeyLock("saga", "CONCAT(@tenant, N'|', @saga_type, N'|', @correlation_id)")}
            INSERT INTO {S}.saga (tenant, saga_type, correlation_id, id, version, status, state_schema_version, state, recent_message_ids, timeout_id, timeout_generation, completed_at, purge_after)
            SELECT @tenant, @saga_type, @correlation_id, @id, 0, @status, @state_schema_version, @state, @recent, @timeout_id, @timeout_generation, @completed_at, @purge_after
            WHERE NOT EXISTS (SELECT 1 FROM {S}.saga WHERE tenant = @tenant AND saga_type = @saga_type AND correlation_id = @correlation_id)
            """;
        AcquireLease = $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @acquired TABLE (fence bigint);
            UPDATE {S}.lease WITH (UPDLOCK, HOLDLOCK) SET owner = @owner, fence = fence + 1, expires_at = @expires
            OUTPUT inserted.fence INTO @acquired
            WHERE resource = @resource AND expires_at <= @now;
            IF NOT EXISTS (SELECT 1 FROM @acquired)
                INSERT INTO {S}.lease (resource, owner, fence, expires_at)
                OUTPUT inserted.fence INTO @acquired
                SELECT @resource, @owner, 1, @expires
                WHERE NOT EXISTS (SELECT 1 FROM {S}.lease WITH (UPDLOCK, HOLDLOCK) WHERE resource = @resource);
            COMMIT TRANSACTION;
            SELECT fence FROM @acquired;
            """;
        StampVersion = $"""
            IF NOT EXISTS (SELECT 1 FROM {S}.schema_version WITH (UPDLOCK, HOLDLOCK) WHERE component = 'messaging')
                INSERT INTO {S}.schema_version (component, version, applied_at) VALUES ('messaging', @version, @now);
            IF NOT EXISTS (SELECT 1 FROM {S}.schema_version WITH (UPDLOCK, HOLDLOCK) WHERE component = '{OwnerComponent}')
                INSERT INTO {S}.schema_version (component, version, applied_at) VALUES ('{OwnerComponent}', @version, @now);
            """;
        PurgeSagas = $"DELETE TOP (@max) FROM {S}.saga WHERE status = 1 AND purge_after <= @now";
        AddQuarantine = $"""
            IF @message_id IS NOT NULL
            BEGIN
                {KeyLock("quarantine", "CONCAT(@tenant, N'|', @consumer, N'|', @message_id)")}
            END;
            INSERT INTO {S}.quarantine (quarantine_id, tenant, consumer, message_id, reason, description, delivery_count, envelope, payload, quarantined_at, status)
            SELECT @id, @tenant, @consumer, @message_id, @reason, @description, @delivery_count, @envelope, @payload, @now, 0
            WHERE @message_id IS NULL
               OR NOT EXISTS (SELECT 1 FROM {S}.quarantine WHERE tenant = @tenant AND consumer = @consumer AND message_id = @message_id AND status = 0)
            """;
        // Together the two statements affect one row at most: a key that the update took over exists, so the insert does nothing.
        ClaimReceipt = $"""
            {KeyLock("receipt", "CONCAT(@tenant, N'|', @scope, N'|', @key)")}
            UPDATE {S}.receipt SET request_hash = @hash, result = NULL, expires_at = @expires
            WHERE tenant = @tenant AND scope = @scope AND receipt_key = @key AND expires_at <= @now;
            INSERT INTO {S}.receipt (tenant, scope, receipt_key, request_hash, expires_at)
            SELECT @tenant, @scope, @key, @hash, @expires
            WHERE NOT EXISTS (SELECT 1 FROM {S}.receipt WHERE tenant = @tenant AND scope = @scope AND receipt_key = @key)
            """;
        SyncRecurring = $"""
            {KeyLock("recurring", "@name")}
            UPDATE {S}.recurring SET schedule = @schedule, next_due = @due, version = version + 1 WHERE name = @name AND schedule <> @schedule;
            INSERT INTO {S}.recurring (name, schedule, next_due, version)
            SELECT @name, @schedule, @due, 0
            WHERE NOT EXISTS (SELECT 1 FROM {S}.recurring WHERE name = @name)
            """;
        // READPAST: under the default READ COMMITTED a plain read waits for every transaction that is staging a row. Skipping those rows is
        // what is wanted: a row that is not committed is not part of the backlog yet.
        OutboxBacklog = $"SELECT COUNT_BIG(*), MIN(due_at) FROM {S}.outbox WITH (READPAST) WHERE status = 0 AND due_at <= @now";
        ListQuarantine = $"""
            SELECT TOP (@max) quarantine_id, tenant, consumer, message_id, reason, description, delivery_count, CASE WHEN @content = 1 THEN envelope ELSE 0x END, CASE WHEN @content = 1 THEN payload ELSE 0x END, quarantined_at, status, resolved_at, resolved_by, resolution_note FROM {S}.quarantine
            WHERE (@consumer IS NULL OR consumer = @consumer) AND (@reason IS NULL OR reason = @reason) AND (@tenant IS NULL OR tenant = @tenant) AND (@status IS NULL OR status = @status)
            ORDER BY quarantined_at, quarantine_id
            """;
        // READPAST skips rows another statement has locked; UPDLOCK makes this statement lock the rows it selects, so the delete cannot
        // be raced. A row sent before sent_at existed counts from due_at (the two branches keep the sent_at index usable for new rows).
        // The order is the index's, so a batch reads its own rows only; ordering by COALESCE(sent_at, due_at) sorted every expired row first.
        DeleteSentOutbox = $"""
            WITH doomed AS (
                SELECT TOP (@max) tenant, message_id FROM {S}.outbox WITH (ROWLOCK, UPDLOCK, READPAST)
                WHERE status = 1 AND ((sent_at IS NOT NULL AND sent_at < @cutoff) OR (sent_at IS NULL AND due_at < @cutoff))
                ORDER BY sent_at)
            DELETE FROM doomed
            """;
        DeleteInbox = $"""
            WITH doomed AS (
                SELECT TOP (@max) tenant, consumer, message_id FROM {S}.inbox WITH (ROWLOCK, UPDLOCK, READPAST)
                WHERE handled_at < @cutoff
                ORDER BY handled_at)
            DELETE FROM doomed
            """;
        DeleteResolvedQuarantine = $"""
            WITH doomed AS (
                SELECT TOP (@max) quarantine_id FROM {S}.quarantine WITH (ROWLOCK, UPDLOCK, READPAST)
                WHERE status <> 0 AND resolved_at < @cutoff
                ORDER BY resolved_at)
            DELETE FROM doomed
            """;
        DeleteExpiredReceipts = $"""
            WITH doomed AS (
                SELECT TOP (@max) tenant, scope, receipt_key FROM {S}.receipt WITH (ROWLOCK, UPDLOCK, READPAST)
                WHERE expires_at <= @now
                ORDER BY expires_at)
            DELETE FROM doomed
            """;
        // Every claim must reach rows through outbox_ready. On a small table the optimizer may instead scan the clustered index and
        // sort, which keeps update locks on every row it read but did not take; READPAST then lets a claim on the seek plan skip those
        // rows, and the scan plan skip the index keys the seek plan holds, so concurrent claims can all come back empty while rows wait.
        Claim = $"""
            DECLARE @lock int;
            EXEC @lock = sys.sp_getapplock @Resource = @lock_name, @LockMode = N'Shared', @LockOwner = N'Transaction', @LockTimeout = {LockTimeoutMilliseconds};
            IF @lock < 0 THROW 51000, N'Sinew: could not take the outbox ordering lock in shared mode within the timeout. A transaction is holding it for too long.', 1;
            WITH due AS (
                SELECT TOP (@batch) * FROM {S}.outbox WITH (UPDLOCK, READPAST, ROWLOCK, INDEX(outbox_ready))
                WHERE status = 0 AND shard = @shard AND due_at <= @now
                  AND (claim_fence IS NULL OR claim_fence < @fence OR claim_until <= @now)
                ORDER BY sequence)
            UPDATE due SET claim_owner = @owner, claim_fence = @fence, claim_until = @until
            OUTPUT inserted.message_id, inserted.tenant, inserted.message_type, inserted.contract_version, inserted.destination, inserted.topic,
                   inserted.ordering_key, inserted.shard, inserted.envelope, inserted.payload, inserted.payload_hash, inserted.due_at,
                   inserted.sequence, inserted.attempts;
            """;
    }

    public override bool AssignsSequenceAtCommit => true;

    // Insert-if-absent has to be atomic for one key, and the lock has to last as long as the consumer's transaction, which is as long as
    // its handler. A HOLDLOCK existence check does that with a key-range lock, and a range lock on an absent key covers the gap around
    // it, so unrelated keys of one consumer would wait for each other. An application lock on a hash of the key stops only the same key.
    // The unique index stays the guard against a writer that does not go through here.
    private string KeyLock(string kind, string key) => $"""
        DECLARE @key_lock int;
        DECLARE @key_resource nvarchar(255) = N'sinew:{Schema}:{kind}:' + CONVERT(nvarchar(64), HASHBYTES('SHA2_256', {key}), 2);
        EXEC @key_lock = sys.sp_getapplock @Resource = @key_resource, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = {LockTimeoutMilliseconds};
        IF @key_lock < 0 THROW 51003, N'Sinew: could not lock the {kind} key within the timeout. A transaction is holding it for too long.', 1;
        """;

    // The setting stays for the rest of the session. That only adds row-count messages, which the application's own commands ignore.
    public override string Counted(string statement) => "SET NOCOUNT OFF;\n" + statement;

    public override string RecordInbox { get; }

    public override string InsertSaga { get; }

    public override string AcquireLease { get; }

    public override string PurgeSagas { get; }

    public override string AddQuarantine { get; }

    public override string ListQuarantine { get; }

    public override string ClaimReceipt { get; }

    public override string SyncRecurring { get; }

    public override string StoreTime => "SELECT SYSDATETIMEOFFSET()";

    public override string OutboxBacklog { get; }

    public override string DeleteSentOutbox { get; }

    public override string DeleteInbox { get; }

    public override string DeleteResolvedQuarantine { get; }

    public override string DeleteExpiredReceipts { get; }

    public override string StampVersion { get; }

    public override string TableExists(string table) => $"SELECT CASE WHEN OBJECT_ID(N'{S}.{table}', N'U') IS NULL THEN 0 ELSE 1 END";

    private string LockName { get; }

    private string SequenceName { get; }

    private string Claim { get; }

    public override DbCommand SchemaLock(DbConnection connection, DbTransaction transaction) =>
        Db.Command(connection, transaction, """
            DECLARE @lock int;
            EXEC @lock = sys.sp_getapplock @Resource = @name, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 60000;
            IF @lock < 0 THROW 51002, N'Sinew: could not take the schema creation lock within 60 seconds. Another instance is creating the schema.', 1;
            """).With("name", DbType.String, "sinew-schema:" + Schema);

    public override async Task<List<ClaimedOutboxMessage>> ClaimAsync(DbConnection connection, OutboxClaim claim, DateTimeOffset now, CancellationToken ct)
    {
        // The shared application lock lives as long as the transaction, so the claim needs one. If it throws (a row without a
        // sequence), disposing the transaction undoes the claim columns it set.
        var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            var command = Db.Command(connection, transaction, Claim)
                .With("lock_name", DbType.String, LockName)
                .With("shard", DbType.Int32, claim.Shard)
                .With("owner", DbType.String, claim.Owner)
                .With("fence", DbType.Int64, claim.Fence)
                .With("batch", DbType.Int32, claim.BatchSize)
                .WithTime("now", now)
                .WithTime("until", now + claim.ClaimTtl);
            List<ClaimedOutboxMessage> rows;
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    rows = await ReadClaimedAsync(reader, ct).ConfigureAwait(false);
                }
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return rows;
        }
    }

    /// <summary>
    /// Builds the batch that assigns sequences to <paramref name="count"/> staged rows, starting at <paramref name="start"/> in
    /// <paramref name="keys"/>. It returns, as a result set, the position (within the chunk) of every row it updated.
    /// </summary>
    public DbCommand BuildAssign(DbConnection connection, DbTransaction transaction, IReadOnlyList<OutboxKey> keys, int start, int count)
    {
        var values = new StringBuilder();
        var command = Db.Command(connection, transaction, string.Empty);
        for (var i = 0; i < count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            values.Append(i == 0 ? "(@t" : ", (@t").Append(n).Append(", @m").Append(n).Append(", ").Append(n).Append(')');
            command.With("t" + n, DbType.String, keys[start + i].Tenant).With("m" + n, DbType.String, keys[start + i].MessageId);
        }

        // sp_getapplock is re-entrant for one transaction, so every chunk of a large transaction asks again. The lock is held
        // until the transaction ends, which is after COMMIT completes: the next stager gets it only after this one's rows are visible.
        // sp_sequence_get_range reserves the values; rows then take them in staging order (the position in the VALUES list).
        command.CommandText = $"""
            DECLARE @lock int, @first sql_variant;
            EXEC @lock = sys.sp_getapplock @Resource = @lock_name, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = {LockTimeoutMilliseconds};
            IF @lock < 0 THROW 51001, N'Sinew: could not take the outbox ordering lock within the timeout, so the transaction cannot commit its staged messages in order. Another transaction is holding it for too long.', 1;
            EXEC sys.sp_sequence_get_range @sequence_name = @sequence_name, @range_size = @range, @range_first_value = @first OUTPUT;
            UPDATE o SET sequence = CAST(@first AS bigint) + v.pos
            OUTPUT v.pos
            FROM {S}.outbox o
            JOIN (VALUES {values}) AS v (tenant, message_id, pos) ON o.tenant = v.tenant AND o.message_id = v.message_id
            WHERE o.sequence IS NULL;
            """;
        return command
            .With("lock_name", DbType.String, LockName)
            .With("sequence_name", DbType.String, SequenceName)
            .With("range", DbType.Int64, (long)count);
    }

    public override string Script() => SqlAssets.Render(SqlAssets.SqlServerScript, Schema, S, Bin);
}
