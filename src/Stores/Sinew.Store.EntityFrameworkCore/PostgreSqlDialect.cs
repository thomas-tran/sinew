using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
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
        StampVersion = $"INSERT INTO {S}.schema_version (component, version, applied_at) VALUES ('messaging', @version, @now), ('{OwnerComponent}', @version, @now) ON CONFLICT (component) DO NOTHING";
        PurgeSagas = $"""
            DELETE FROM {S}.saga WHERE (tenant, saga_type, correlation_id) IN (
                SELECT tenant, saga_type, correlation_id FROM {S}.saga WHERE status = 1 AND purge_after <= @now LIMIT @max)
            """;
        AddQuarantine = $"""
            INSERT INTO {S}.quarantine (quarantine_id, tenant, consumer, message_id, reason, description, delivery_count, envelope, payload, quarantined_at, status)
            VALUES (@id, @tenant, @consumer, @message_id, @reason, @description, @delivery_count, @envelope, @payload, @now, 0)
            ON CONFLICT (tenant, consumer, message_id) WHERE status = 0 AND message_id IS NOT NULL DO NOTHING
            """;
        ClaimReceipt = $"""
            INSERT INTO {S}.receipt AS r (tenant, scope, receipt_key, request_hash, expires_at) VALUES (@tenant, @scope, @key, @hash, @expires)
            ON CONFLICT (tenant, scope, receipt_key) DO UPDATE SET request_hash = EXCLUDED.request_hash, result = NULL, expires_at = EXCLUDED.expires_at
            WHERE r.expires_at <= @now
            """;
        SyncRecurring = $"""
            INSERT INTO {S}.recurring AS r (name, schedule, next_due, version) VALUES (@name, @schedule, @due, 0)
            ON CONFLICT (name) DO UPDATE SET schedule = EXCLUDED.schedule, next_due = EXCLUDED.next_due, version = r.version + 1
            WHERE r.schedule <> EXCLUDED.schedule
            """;
        DeleteExpiredReceipts = $"""
            WITH doomed AS (
                SELECT tenant, scope, receipt_key FROM {S}.receipt
                WHERE expires_at <= @now
                ORDER BY expires_at LIMIT @max
                FOR UPDATE SKIP LOCKED)
            DELETE FROM {S}.receipt r USING doomed d WHERE r.tenant = d.tenant AND r.scope = d.scope AND r.receipt_key = d.receipt_key
            """;
        OutboxBacklog = $"SELECT count(*), min(due_at) FROM {S}.outbox WHERE status = 0 AND due_at <= @now";
        ListQuarantine = $"""
            SELECT quarantine_id, tenant, consumer, message_id, reason, description, delivery_count, CASE WHEN @content THEN envelope ELSE ''::bytea END, CASE WHEN @content THEN payload ELSE ''::bytea END, quarantined_at, status, resolved_at, resolved_by, resolution_note FROM {S}.quarantine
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

    public override string RecordInbox { get; }

    public override string InsertSaga { get; }

    public override string AcquireLease { get; }

    public override string PurgeSagas { get; }

    public override string AddQuarantine { get; }

    public override string ListQuarantine { get; }

    public override string ClaimReceipt { get; }

    public override string SyncRecurring { get; }

    public override string StoreTime => "SELECT clock_timestamp()";

    public override string OutboxBacklog { get; }

    public override string DeleteSentOutbox { get; }

    public override string DeleteInbox { get; }

    public override string DeleteResolvedQuarantine { get; }

    public override string DeleteExpiredReceipts { get; }

    public override string StampVersion { get; }

    public override string TableExists(string table) => $"SELECT to_regclass('{S}.{table}') IS NOT NULL";

    private string Claim { get; }

    // Serializes concurrent starters: two CREATE TABLE IF NOT EXISTS statements can still race on the catalog. The key is the one the
    // PostgreSQL ADO store takes (PostgreSqlSchema), so the two stores also wait for each other on one schema, and the second finds the
    // first one's owner row and refuses. The packages do not reference each other, so the value is repeated.
    public override DbCommand SchemaLock(DbConnection connection, DbTransaction transaction) =>
        Db.Command(connection, transaction, "SELECT pg_advisory_xact_lock(@key)").With("key", DbType.Int64, 0x5149_4E45_5701);

    public override async Task<List<ClaimedOutboxMessage>> ClaimAsync(DbConnection connection, OutboxClaim claim, DateTimeOffset now, CancellationToken ct)
    {
        // The claim is an UPDATE ... RETURNING that autocommits before the rows are read, so a row that cannot be read (one without a
        // sequence) would stay claimed until the claim expires. In a transaction, a throw undoes the claim.
        var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            var command = Db.Command(connection, transaction, Claim)
                .With("shard", DbType.Int32, claim.Shard)
                .With("owner", DbType.String, claim.Owner)
                .With("fence", DbType.Int64, claim.Fence)
                .With("batch", DbType.Int32, claim.BatchSize)
                .WithTime("now", now)
                .WithTime("until", now + claim.ClaimTtl);
            await using (command.ConfigureAwait(false))
            {
                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                List<ClaimedOutboxMessage> rows;
                await using (reader.ConfigureAwait(false))
                {
                    rows = await ReadClaimedAsync(reader, ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return rows;
            }
        }
    }

    public override string Script() => SqlAssets.Render(SqlAssets.PostgreSqlScript, Schema, S);
}
