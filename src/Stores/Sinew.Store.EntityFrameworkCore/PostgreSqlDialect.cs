using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging;

namespace Sinew.Store.EntityFrameworkCore;

/// <summary>
/// PostgreSQL. Claims use <c>FOR UPDATE SKIP LOCKED</c>. Outbox sequences are drawn at commit by a deferred constraint trigger
/// under a transaction-scoped advisory lock, exactly as in the ADO.NET PostgreSQL store (ADR M2), so EF Core does nothing extra:
/// its INSERT leaves <c>sequence</c> null and the trigger fills it when the transaction commits, whoever commits it.
/// </summary>
internal sealed class PostgreSqlDialect : StoreDialect
{
    public PostgreSqlDialect(string schema)
        : base(schema, "\"" + schema + "\"")
    {
        RecordInbox = $"INSERT INTO {S}.inbox (tenant, consumer, message_id, payload_hash, handled_at) VALUES (@tenant, @consumer, @message_id, @hash, @now) ON CONFLICT DO NOTHING";
        InsertSaga = $"""
            INSERT INTO {S}.saga (tenant, saga_type, correlation_id, id, version, status, state_schema_version, state, recent_message_ids, timeout_id, timeout_generation, completed_at, purge_after)
            VALUES (@tenant, @saga_type, @correlation_id, @id, 0, @status, @state_schema_version, @state, @recent, @timeout_id, @timeout_generation, @completed_at, @purge_after)
            ON CONFLICT DO NOTHING
            """;
        AcquireLease = $"""
            INSERT INTO {S}.lease AS l (resource, owner, fence, expires_at) VALUES (@resource, @owner, 1, @expires)
            ON CONFLICT (resource) DO UPDATE SET owner = EXCLUDED.owner, fence = l.fence + 1, expires_at = EXCLUDED.expires_at
            WHERE l.expires_at <= @now
            RETURNING fence
            """;
        StampVersion = $"INSERT INTO {S}.schema_version (component, version, applied_at) VALUES ('messaging', @version, @now) ON CONFLICT (component) DO NOTHING";
        PurgeSagas = $"""
            DELETE FROM {S}.saga WHERE (tenant, saga_type, correlation_id) IN (
                SELECT tenant, saga_type, correlation_id FROM {S}.saga WHERE status = 1 AND purge_after <= @now LIMIT @max)
            """;
        AddQuarantine = $"""
            INSERT INTO {S}.quarantine (quarantine_id, tenant, consumer, message_id, reason, description, delivery_count, envelope, payload, quarantined_at, status)
            VALUES (@id, @tenant, @consumer, @message_id, @reason, @description, @delivery_count, @envelope, @payload, @now, 0)
            ON CONFLICT (tenant, consumer, message_id) WHERE status = 0 AND message_id IS NOT NULL DO NOTHING
            """;
        OutboxBacklog = $"SELECT count(*), min(due_at) FROM {S}.outbox WHERE status = 0 AND due_at <= @now";
        ListQuarantine = $"""
            SELECT {QuarantineColumns} FROM {S}.quarantine
            WHERE (@consumer::text IS NULL OR consumer = @consumer) AND (@reason::text IS NULL OR reason = @reason) AND (@tenant::text IS NULL OR tenant = @tenant) AND (@status::smallint IS NULL OR status = @status)
            ORDER BY quarantined_at, quarantine_id LIMIT @max
            """;
        DeleteSentOutbox = $"""
            WITH doomed AS (
                SELECT tenant, message_id FROM {S}.outbox
                WHERE status = 1 AND COALESCE(sent_at, due_at) < @cutoff
                ORDER BY COALESCE(sent_at, due_at) LIMIT @max
                FOR UPDATE SKIP LOCKED)
            DELETE FROM {S}.outbox o USING doomed d WHERE o.tenant = d.tenant AND o.message_id = d.message_id
            """;
        DeleteInbox = $"""
            WITH doomed AS (
                SELECT tenant, consumer, message_id FROM {S}.inbox
                WHERE handled_at < @cutoff
                ORDER BY handled_at LIMIT @max
                FOR UPDATE SKIP LOCKED)
            DELETE FROM {S}.inbox i USING doomed d WHERE i.tenant = d.tenant AND i.consumer = d.consumer AND i.message_id = d.message_id
            """;
        DeleteResolvedQuarantine = $"""
            WITH doomed AS (
                SELECT quarantine_id FROM {S}.quarantine
                WHERE status <> 0 AND resolved_at < @cutoff
                ORDER BY resolved_at LIMIT @max
                FOR UPDATE SKIP LOCKED)
            DELETE FROM {S}.quarantine q USING doomed d WHERE q.quarantine_id = d.quarantine_id
            """;
        Claim = $"""
            WITH due AS (
                SELECT tenant, message_id FROM {S}.outbox
                WHERE status = 0 AND shard = @shard AND due_at <= @now
                  AND (claim_fence IS NULL OR claim_fence < @fence OR claim_until <= @now)
                ORDER BY sequence NULLS LAST
                LIMIT @batch
                FOR UPDATE SKIP LOCKED)
            UPDATE {S}.outbox o
            SET claim_owner = @owner, claim_fence = @fence, claim_until = @until
            FROM due
            WHERE o.tenant = due.tenant AND o.message_id = due.message_id
            RETURNING o.message_id, o.tenant, o.message_type, o.contract_version, o.destination, o.topic, o.ordering_key,
                      o.shard, o.envelope, o.payload, o.payload_hash, o.due_at, o.sequence, o.attempts
            """;
    }

    public override EfCoreStoreProvider Provider => EfCoreStoreProvider.PostgreSql;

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

    private string Claim { get; }

    // Serializes concurrent starters: two CREATE TABLE IF NOT EXISTS statements can still race on the catalog.
    public override DbCommand SchemaLock(DbConnection connection, DbTransaction transaction) =>
        Db.Command(connection, transaction, "SELECT pg_advisory_xact_lock(@key)").With("key", DbType.Int64, 0x5149_4E45_5702);

    public override async Task<List<ClaimedOutboxMessage>> ClaimAsync(DbConnection connection, OutboxClaim claim, DateTimeOffset now, CancellationToken ct)
    {
        // One statement, so autocommit is enough: the row locks last for the statement and SKIP LOCKED never waits.
        var command = Db.Command(connection, null, Claim)
            .With("shard", DbType.Int32, claim.Shard)
            .With("owner", DbType.String, claim.Owner)
            .With("fence", DbType.Int64, claim.Fence)
            .With("batch", DbType.Int32, claim.BatchSize)
            .WithTime("now", now)
            .WithTime("until", now + claim.ClaimTtl);
        await using (command.ConfigureAwait(false))
        {
            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                return await ReadClaimedAsync(reader, ct).ConfigureAwait(false);
            }
        }
    }

    public override string Script() => string.Create(CultureInfo.InvariantCulture, $$"""
        CREATE SCHEMA IF NOT EXISTS {{S}};

        CREATE TABLE IF NOT EXISTS {{S}}.schema_version (
            component  text        PRIMARY KEY,
            version    integer     NOT NULL,
            applied_at timestamptz NOT NULL
        );

        -- Assigned by outbox_assign_sequence at commit, not at insert, so sequence order is commit order (ADR M2).
        CREATE SEQUENCE IF NOT EXISTS {{S}}.outbox_sequence;

        -- One row per staged message. "sequence" orders rows within a shard and is NULL until the staging transaction commits.
        -- Rows stay after sending (status 1) until retention removes them. message_id is text: an ID is an opaque string on the wire.
        CREATE TABLE IF NOT EXISTS {{S}}.outbox (
            sequence         bigint      NULL,
            message_id       text        NOT NULL,
            tenant           text        NOT NULL DEFAULT '',
            message_type     text        NOT NULL,
            contract_version integer     NOT NULL,
            destination      text        NOT NULL,
            topic            text        NULL,
            ordering_key     text        NULL,
            shard            integer     NOT NULL,
            envelope         bytea       NOT NULL,
            payload          bytea       NOT NULL,
            payload_hash     bytea       NOT NULL,
            due_at           timestamptz NOT NULL,
            status           smallint    NOT NULL DEFAULT 0,
            claim_owner      text        NULL,
            claim_fence      bigint      NULL,
            claim_until      timestamptz NULL,
            attempts         integer     NOT NULL DEFAULT 0,
            last_error       text        NULL,
            sent_at          timestamptz NULL,
            stage_ordinal    bigint      NOT NULL DEFAULT 0,
            CONSTRAINT outbox_message_unique UNIQUE (tenant, message_id),
            CONSTRAINT outbox_sequence_unique UNIQUE (sequence)
        );
        CREATE INDEX IF NOT EXISTS outbox_ready ON {{S}}.outbox (shard, sequence) WHERE status = 0;
        CREATE INDEX IF NOT EXISTS outbox_message_id ON {{S}}.outbox (message_id);

        -- Added after the first layout of this schema version. A database created earlier gets the column here; the ALTER is guarded
        -- because it takes an exclusive lock even when the column exists, and this script runs on every start.
        DO $do$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = '{{Schema}}' AND table_name = 'outbox' AND column_name = 'sent_at') THEN
                ALTER TABLE {{S}}.outbox ADD COLUMN sent_at timestamptz NULL;
            END IF;
        END
        $do$;
        -- Lets retention find the oldest sent rows. Rows sent before sent_at existed count from due_at.
        CREATE INDEX IF NOT EXISTS outbox_sent ON {{S}}.outbox ((COALESCE(sent_at, due_at))) WHERE status = 1;
        -- Lets the trigger find the rows still waiting for a sequence without scanning the table.
        CREATE INDEX IF NOT EXISTS outbox_unsequenced ON {{S}}.outbox (stage_ordinal) WHERE sequence IS NULL;

        -- The sequence is drawn at commit, under a lock that lasts until the transaction ends, so the next stager draws only after
        -- the previous transaction is visible. One lock per outbox, not per shard: opposite-order staging on two shards would deadlock.
        -- The first firing in a transaction numbers every row still without a sequence, in staging order (stage_ordinal), because EF Core
        -- inserts a batch in primary key order, not in the order the rows were added. Rows visible with a NULL sequence are this
        -- transaction's own: other transactions' uncommitted rows are invisible, and committed rows always have one. Later firings find nothing.
        CREATE OR REPLACE FUNCTION {{S}}.outbox_assign_sequence() RETURNS trigger LANGUAGE plpgsql AS $fn$
        DECLARE
            n bigint;
            first_value bigint;
        BEGIN
            PERFORM pg_advisory_xact_lock(1397509463, hashtext('{{Schema}}.outbox'));
            SELECT count(*) INTO n FROM {{S}}.outbox WHERE sequence IS NULL;
            IF n = 0 THEN
                RETURN NULL;
            END IF;
            first_value := nextval('{{S}}.outbox_sequence');
            PERFORM setval('{{S}}.outbox_sequence', first_value + n - 1);
            UPDATE {{S}}.outbox o SET sequence = first_value + r.rn - 1
            FROM (SELECT tenant, message_id, row_number() OVER (ORDER BY stage_ordinal, ctid) AS rn FROM {{S}}.outbox WHERE sequence IS NULL) r
            WHERE o.tenant = r.tenant AND o.message_id = r.message_id;
            RETURN NULL;
        END
        $fn$;

        -- Deferred triggers of one transaction fire at commit in insertion order. Created only when missing: CREATE OR REPLACE TRIGGER
        -- would lock the outbox against writers on every start.
        DO $do$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'outbox_assign_sequence' AND tgrelid = '{{S}}.outbox'::regclass) THEN
                CREATE CONSTRAINT TRIGGER outbox_assign_sequence
                    AFTER INSERT ON {{S}}.outbox
                    DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION {{S}}.outbox_assign_sequence();
            END IF;
        END
        $do$;

        CREATE TABLE IF NOT EXISTS {{S}}.inbox (
            tenant       text        NOT NULL DEFAULT '',
            consumer     text        NOT NULL,
            message_id   text        NOT NULL,
            payload_hash bytea       NOT NULL,
            handled_at   timestamptz NOT NULL,
            PRIMARY KEY (tenant, consumer, message_id)
        );
        -- Lets retention find records past the dedupe window.
        CREATE INDEX IF NOT EXISTS inbox_handled ON {{S}}.inbox (handled_at);

        -- Messages a consumer refused, parked until an operator replays or discards them (see the PostgreSQL store). status: 0 active,
        -- 1 replayed, 2 discarded. The partial unique index stops a message redelivered before its settlement from being parked twice.
        CREATE TABLE IF NOT EXISTS {{S}}.quarantine (
            quarantine_id   text        PRIMARY KEY,
            tenant          text        NOT NULL DEFAULT '',
            consumer        text        NOT NULL,
            message_id      text        NULL,
            reason          text        NOT NULL,
            description     text        NULL,
            delivery_count  integer     NOT NULL,
            envelope        bytea       NOT NULL,
            payload         bytea       NOT NULL,
            quarantined_at  timestamptz NOT NULL,
            status          smallint    NOT NULL DEFAULT 0,
            resolved_at     timestamptz NULL,
            resolved_by     text        NULL,
            resolution_note text        NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS quarantine_active_message ON {{S}}.quarantine (tenant, consumer, message_id) WHERE status = 0 AND message_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS quarantine_listing ON {{S}}.quarantine (quarantined_at, quarantine_id);
        CREATE INDEX IF NOT EXISTS quarantine_resolved ON {{S}}.quarantine (resolved_at) WHERE status <> 0;

        -- recent_message_ids is a JSON array of message IDs.
        CREATE TABLE IF NOT EXISTS {{S}}.saga (
            tenant               text        NOT NULL DEFAULT '',
            saga_type            text        NOT NULL,
            correlation_id       text        NOT NULL,
            id                   text        NOT NULL,
            version              integer     NOT NULL,
            status               smallint    NOT NULL DEFAULT 0,
            state_schema_version integer     NOT NULL DEFAULT 1,
            state                bytea       NOT NULL,
            recent_message_ids   text        NOT NULL DEFAULT '[]',
            timeout_id           text        NULL,
            timeout_generation   integer     NOT NULL DEFAULT 0,
            completed_at         timestamptz NULL,
            purge_after          timestamptz NULL,
            PRIMARY KEY (tenant, saga_type, correlation_id)
        );
        CREATE INDEX IF NOT EXISTS saga_purge ON {{S}}.saga (purge_after) WHERE status = 1;

        -- "fence" only ever grows: every new acquisition increments it, a renewal keeps it.
        CREATE TABLE IF NOT EXISTS {{S}}.lease (
            resource   text        PRIMARY KEY,
            owner      text        NOT NULL,
            fence      bigint      NOT NULL,
            expires_at timestamptz NOT NULL
        );
        """);
}
