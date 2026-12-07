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
            INSERT INTO {S}.inbox (tenant, consumer, message_id, payload_hash, handled_at)
            SELECT @tenant, @consumer, @message_id, @hash, @now
            WHERE NOT EXISTS (SELECT 1 FROM {S}.inbox WITH (UPDLOCK, HOLDLOCK) WHERE tenant = @tenant AND consumer = @consumer AND message_id = @message_id)
            """;
        InsertSaga = $"""
            INSERT INTO {S}.saga (tenant, saga_type, correlation_id, id, version, status, state_schema_version, state, recent_message_ids, timeout_id, timeout_generation, completed_at, purge_after)
            SELECT @tenant, @saga_type, @correlation_id, @id, 0, @status, @state_schema_version, @state, @recent, @timeout_id, @timeout_generation, @completed_at, @purge_after
            WHERE NOT EXISTS (SELECT 1 FROM {S}.saga WITH (UPDLOCK, HOLDLOCK) WHERE tenant = @tenant AND saga_type = @saga_type AND correlation_id = @correlation_id)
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
                INSERT INTO {S}.schema_version (component, version, applied_at) VALUES ('messaging', @version, @now)
            """;
        PurgeSagas = $"DELETE TOP (@max) FROM {S}.saga WHERE status = 1 AND purge_after <= @now";
        AddQuarantine = $"""
            INSERT INTO {S}.quarantine (quarantine_id, tenant, consumer, message_id, reason, description, delivery_count, envelope, payload, quarantined_at, status)
            SELECT @id, @tenant, @consumer, @message_id, @reason, @description, @delivery_count, @envelope, @payload, @now, 0
            WHERE @message_id IS NULL
               OR NOT EXISTS (SELECT 1 FROM {S}.quarantine WITH (UPDLOCK, HOLDLOCK) WHERE tenant = @tenant AND consumer = @consumer AND message_id = @message_id AND status = 0)
            """;
        // READPAST: under the default READ COMMITTED a plain read waits for every transaction that is staging a row. Skipping those rows is
        // what is wanted: a row that is not committed is not part of the backlog yet.
        OutboxBacklog = $"SELECT COUNT_BIG(*), MIN(due_at) FROM {S}.outbox WITH (READPAST) WHERE status = 0 AND due_at <= @now";
        ListQuarantine = $"""
            SELECT TOP (@max) {QuarantineColumns} FROM {S}.quarantine
            WHERE (@consumer IS NULL OR consumer = @consumer) AND (@reason IS NULL OR reason = @reason) AND (@tenant IS NULL OR tenant = @tenant) AND (@status IS NULL OR status = @status)
            ORDER BY quarantined_at, quarantine_id
            """;
        // READPAST skips rows another statement has locked; UPDLOCK makes this statement lock the rows it selects, so the delete cannot
        // be raced. A row sent before sent_at existed counts from due_at (the two branches keep the sent_at index usable for new rows).
        DeleteSentOutbox = $"""
            WITH doomed AS (
                SELECT TOP (@max) tenant, message_id FROM {S}.outbox WITH (ROWLOCK, UPDLOCK, READPAST)
                WHERE status = 1 AND ((sent_at IS NOT NULL AND sent_at < @cutoff) OR (sent_at IS NULL AND due_at < @cutoff))
                ORDER BY COALESCE(sent_at, due_at))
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
        Claim = $"""
            DECLARE @lock int;
            EXEC @lock = sys.sp_getapplock @Resource = @lock_name, @LockMode = N'Shared', @LockOwner = N'Transaction', @LockTimeout = {LockTimeoutMilliseconds};
            IF @lock < 0 THROW 51000, N'Sinew: could not take the outbox ordering lock in shared mode within the timeout. A transaction is holding it for too long.', 1;
            WITH due AS (
                SELECT TOP (@batch) * FROM {S}.outbox WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE status = 0 AND shard = @shard AND due_at <= @now
                  AND (claim_fence IS NULL OR claim_fence < @fence OR claim_until <= @now)
                ORDER BY sequence)
            UPDATE due SET claim_owner = @owner, claim_fence = @fence, claim_until = @until
            OUTPUT inserted.message_id, inserted.tenant, inserted.message_type, inserted.contract_version, inserted.destination, inserted.topic,
                   inserted.ordering_key, inserted.shard, inserted.envelope, inserted.payload, inserted.payload_hash, inserted.due_at,
                   inserted.sequence, inserted.attempts;
            """;
    }

    public override EfCoreStoreProvider Provider => EfCoreStoreProvider.SqlServer;

    public override bool AssignsSequenceAtCommit => true;

    public override string RecordInbox { get; }

    public override string InsertSaga { get; }

    public override string AcquireLease { get; }

    public override string PurgeSagas { get; }

    public override string AddQuarantine { get; }

    public override string ListQuarantine { get; }

    public override string OutboxBacklog { get; }

    public override string DeleteSentOutbox { get; }

    public override string DeleteInbox { get; }

    public override string DeleteResolvedQuarantine { get; }

    public override string StampVersion { get; }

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

    public override string Script() => string.Create(CultureInfo.InvariantCulture, $$"""
        IF SCHEMA_ID(N'{{Schema}}') IS NULL EXEC(N'CREATE SCHEMA {{S}}');

        IF OBJECT_ID(N'{{S}}.schema_version', N'U') IS NULL
            CREATE TABLE {{S}}.schema_version (
                component  nvarchar(64)   NOT NULL CONSTRAINT schema_version_pk PRIMARY KEY,
                version    int            NOT NULL,
                applied_at datetimeoffset NOT NULL
            );

        -- Values are reserved by the client just before COMMIT, under an exclusive application lock (ADR M4).
        IF OBJECT_ID(N'{{S}}.outbox_sequence', N'SO') IS NULL
            CREATE SEQUENCE {{S}}.outbox_sequence AS bigint START WITH 1 INCREMENT BY 1;

        -- One row per staged message. "sequence" orders rows within a shard and is NULL until the staging transaction is about to
        -- commit. Rows stay after sending (status 1) until retention removes them. message_id is text: an ID is an opaque string on the wire (broker IDs run to 128 characters).
        -- LOCK_ESCALATION = DISABLE: a transaction that stages thousands of rows must not take a table lock, which would make
        -- READPAST claims and the sequence step wait on it.
        IF OBJECT_ID(N'{{S}}.outbox', N'U') IS NULL
        BEGIN
            CREATE TABLE {{S}}.outbox (
                sequence         bigint         NULL,
                message_id       nvarchar(128)  {{Bin}} NOT NULL,
                tenant           nvarchar(128)  {{Bin}} NOT NULL CONSTRAINT outbox_tenant_default DEFAULT N'',
                message_type     nvarchar(256)  NOT NULL,
                contract_version int            NOT NULL,
                destination      nvarchar(256)  NOT NULL,
                topic            nvarchar(512)  NULL,
                ordering_key     nvarchar(512)  NULL,
                shard            int            NOT NULL,
                envelope         varbinary(max) NOT NULL,
                payload          varbinary(max) NOT NULL,
                payload_hash     varbinary(64)  NOT NULL,
                due_at           datetimeoffset NOT NULL,
                status           smallint       NOT NULL CONSTRAINT outbox_status_default DEFAULT 0,
                claim_owner      nvarchar(256)  NULL,
                claim_fence      bigint         NULL,
                claim_until      datetimeoffset NULL,
                attempts         int            NOT NULL CONSTRAINT outbox_attempts_default DEFAULT 0,
                last_error       nvarchar(max)  NULL,
                sent_at          datetimeoffset NULL,
                stage_ordinal    bigint         NOT NULL CONSTRAINT outbox_ordinal_default DEFAULT 0,
                CONSTRAINT outbox_message_unique PRIMARY KEY CLUSTERED (tenant, message_id)
            );
            ALTER TABLE {{S}}.outbox SET (LOCK_ESCALATION = DISABLE);
        END;

        -- Added after the first layout of this schema version: a database created earlier gets the column here. The index goes through
        -- EXEC because a batch that names a column the table does not have yet fails to compile, before the ALTER above it has run.
        IF COL_LENGTH(N'{{S}}.outbox', N'sent_at') IS NULL
            ALTER TABLE {{S}}.outbox ADD sent_at datetimeoffset NULL;
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{{S}}.outbox') AND name = N'outbox_sent')
            EXEC(N'CREATE INDEX outbox_sent ON {{S}}.outbox (sent_at) WHERE status = 1');

        -- Filtered, because a UNIQUE constraint on SQL Server treats all NULLs as one value, and many rows wait with no sequence.
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{{S}}.outbox') AND name = N'outbox_sequence_unique')
            CREATE UNIQUE INDEX outbox_sequence_unique ON {{S}}.outbox (sequence) WHERE sequence IS NOT NULL;
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{{S}}.outbox') AND name = N'outbox_ready')
            CREATE INDEX outbox_ready ON {{S}}.outbox (shard, sequence) WHERE status = 0;
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{{S}}.outbox') AND name = N'outbox_message_id')
            CREATE INDEX outbox_message_id ON {{S}}.outbox (message_id);

        IF OBJECT_ID(N'{{S}}.inbox', N'U') IS NULL
            CREATE TABLE {{S}}.inbox (
                tenant       nvarchar(128)  {{Bin}} NOT NULL CONSTRAINT inbox_tenant_default DEFAULT N'',
                consumer     nvarchar(256)  {{Bin}} NOT NULL,
                message_id   nvarchar(128)  {{Bin}} NOT NULL,
                payload_hash varbinary(64)  NOT NULL,
                handled_at   datetimeoffset NOT NULL,
                CONSTRAINT inbox_pk PRIMARY KEY NONCLUSTERED (tenant, consumer, message_id)
            );

        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{{S}}.inbox') AND name = N'inbox_handled')
            CREATE INDEX inbox_handled ON {{S}}.inbox (handled_at);

        -- Messages a consumer refused, parked until an operator replays or discards them. status: 0 active, 1 replayed, 2 discarded. The
        -- filtered unique index stops a message redelivered before its settlement from being parked twice while it is active.
        IF OBJECT_ID(N'{{S}}.quarantine', N'U') IS NULL
            CREATE TABLE {{S}}.quarantine (
                quarantine_id   nvarchar(128)  {{Bin}} NOT NULL CONSTRAINT quarantine_pk PRIMARY KEY,
                tenant          nvarchar(128)  {{Bin}} NOT NULL CONSTRAINT quarantine_tenant_default DEFAULT N'',
                consumer        nvarchar(256)  {{Bin}} NOT NULL,
                message_id      nvarchar(128)  {{Bin}} NULL,
                reason          nvarchar(256)  NOT NULL,
                description     nvarchar(max)  NULL,
                delivery_count  int            NOT NULL,
                envelope        varbinary(max) NOT NULL,
                payload         varbinary(max) NOT NULL,
                quarantined_at  datetimeoffset NOT NULL,
                status          smallint       NOT NULL CONSTRAINT quarantine_status_default DEFAULT 0,
                resolved_at     datetimeoffset NULL,
                resolved_by     nvarchar(256)  NULL,
                resolution_note nvarchar(max)  NULL
            );
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{{S}}.quarantine') AND name = N'quarantine_active_message')
            CREATE UNIQUE INDEX quarantine_active_message ON {{S}}.quarantine (tenant, consumer, message_id) WHERE status = 0 AND message_id IS NOT NULL;
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{{S}}.quarantine') AND name = N'quarantine_listing')
            CREATE INDEX quarantine_listing ON {{S}}.quarantine (quarantined_at, quarantine_id);
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{{S}}.quarantine') AND name = N'quarantine_resolved')
            CREATE INDEX quarantine_resolved ON {{S}}.quarantine (resolved_at) WHERE status <> 0;

        -- The inbox and saga keys can exceed the 900 bytes a clustered index allows, so their primary keys are nonclustered (limit 1,700 bytes).
        -- recent_message_ids is a JSON array of message IDs.
        IF OBJECT_ID(N'{{S}}.saga', N'U') IS NULL
            CREATE TABLE {{S}}.saga (
                tenant               nvarchar(128)  {{Bin}} NOT NULL CONSTRAINT saga_tenant_default DEFAULT N'',
                saga_type            nvarchar(256)  {{Bin}} NOT NULL,
                correlation_id       nvarchar(256)  {{Bin}} NOT NULL,
                id                   nvarchar(128)  NOT NULL,
                version              int            NOT NULL,
                status               smallint       NOT NULL CONSTRAINT saga_status_default DEFAULT 0,
                state_schema_version int            NOT NULL CONSTRAINT saga_schema_default DEFAULT 1,
                state                varbinary(max) NOT NULL,
                recent_message_ids   nvarchar(max)  NOT NULL CONSTRAINT saga_recent_default DEFAULT N'[]',
                timeout_id           nvarchar(128)  NULL,
                timeout_generation   int            NOT NULL CONSTRAINT saga_generation_default DEFAULT 0,
                completed_at         datetimeoffset NULL,
                purge_after          datetimeoffset NULL,
                CONSTRAINT saga_pk PRIMARY KEY NONCLUSTERED (tenant, saga_type, correlation_id)
            );
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{{S}}.saga') AND name = N'saga_purge')
            CREATE INDEX saga_purge ON {{S}}.saga (purge_after) WHERE status = 1;

        -- "fence" only ever grows: every new acquisition increments it, a renewal keeps it.
        IF OBJECT_ID(N'{{S}}.lease', N'U') IS NULL
            CREATE TABLE {{S}}.lease (
                resource   nvarchar(256)  {{Bin}} NOT NULL CONSTRAINT lease_pk PRIMARY KEY,
                owner      nvarchar(256)  {{Bin}} NOT NULL,
                fence      bigint         NOT NULL,
                expires_at datetimeoffset NOT NULL
            );
        """);
}
