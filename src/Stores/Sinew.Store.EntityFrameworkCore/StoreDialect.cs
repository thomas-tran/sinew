using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging;

namespace Sinew.Store.EntityFrameworkCore;

/// <summary>
/// The SQL of the store for one provider and one schema. Statements that both providers run the same way live here; the few that
/// differ (claim, insert-if-absent, lease upsert, purge, ordering at commit) are overridden. The schema name is validated and
/// quoted, so it is safe to place in the text; every value is a parameter.
/// </summary>
internal abstract partial class StoreDialect
{
    private const string PostgreSqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private const string SqlServerProvider = "Microsoft.EntityFrameworkCore.SqlServer";

    // The most ids sent in one IN list. SQL Server allows 2,100 parameters per command.
    public const int MaxIdsPerStatement = 1000;

    protected StoreDialect(string schema, string quotedSchema)
    {
        ValidateSchema(schema);
        Schema = schema;
        S = quotedSchema;
        Stage = $"""
            INSERT INTO {S}.outbox (message_id, tenant, message_type, contract_version, destination, topic, ordering_key, shard, envelope, payload, payload_hash, due_at, stage_ordinal)
            VALUES (@message_id, @tenant, @message_type, @contract_version, @destination, @topic, @ordering_key, @shard, @envelope, @payload, @payload_hash, @due_at, @stage_ordinal)
            """;
        CancelStaged = $"DELETE FROM {S}.outbox WHERE message_id = @message_id AND tenant = @tenant AND status = 0 AND claim_fence IS NULL";
        RemoveClaimed = $"DELETE FROM {S}.outbox WHERE sequence = @sequence AND claim_fence = @fence AND status = 0";
        OutboxHolds = $"SELECT 1 FROM {S}.outbox WHERE tenant = @tenant AND message_id = @message_id";
        ReadInbox = $"SELECT payload_hash FROM {S}.inbox WHERE tenant = @tenant AND consumer = @consumer AND message_id = @message_id";
        ReplaceInboxHash = $"UPDATE {S}.inbox SET payload_hash = @hash WHERE tenant = @tenant AND consumer = @consumer AND message_id = @message_id";
        LoadSaga = $"""
            SELECT id, version, status, state_schema_version, state, recent_message_ids, timeout_id, timeout_generation, completed_at, purge_after
            FROM {S}.saga WHERE tenant = @tenant AND saga_type = @saga_type AND correlation_id = @correlation_id
            """;
        UpdateSaga = $"""
            UPDATE {S}.saga
            SET version = @expected + 1, status = @status, state_schema_version = @state_schema_version, state = @state, recent_message_ids = @recent,
                timeout_id = @timeout_id, timeout_generation = @timeout_generation, completed_at = @completed_at, purge_after = @purge_after
            WHERE tenant = @tenant AND saga_type = @saga_type AND correlation_id = @correlation_id AND version = @expected
            """;
        GetQuarantine = $"SELECT {QuarantineColumns} FROM {S}.quarantine WHERE quarantine_id = @id";
        ResolveQuarantine = $"UPDATE {S}.quarantine SET status = @status, resolved_at = @now, resolved_by = @by, resolution_note = @note WHERE quarantine_id = @id AND status = 0";
        ReadReceipt = $"SELECT request_hash, result FROM {S}.receipt WHERE tenant = @tenant AND scope = @scope AND receipt_key = @key";
        CompleteReceipt = $"UPDATE {S}.receipt SET result = @result WHERE tenant = @tenant AND scope = @scope AND receipt_key = @key";
        ReadRecurring = $"SELECT {RecurringColumns} FROM {S}.recurring WHERE name = @name";
        AdvanceRecurring = $"UPDATE {S}.recurring SET next_due = @next, last_fired_due = @fired, version = version + 1 WHERE name = @name AND version = @expected";
        RenewLease = $"UPDATE {S}.lease SET expires_at = @expires WHERE resource = @resource AND owner = @owner AND fence = @fence AND expires_at > @now";
        ReleaseLease = $"UPDATE {S}.lease SET expires_at = @now WHERE resource = @resource AND owner = @owner AND fence = @fence";
    }

    /// <summary>The schema name as the model and the database know it.</summary>
    public string Schema { get; }

    /// <summary>
    /// Whether the client assigns outbox sequences in a step that runs just before commit (SQL Server). PostgreSQL does it in a
    /// deferred trigger, so the client does nothing.
    /// </summary>
    public virtual bool AssignsSequenceAtCommit => false;

    public string Stage { get; }

    public string CancelStaged { get; }

    public string RemoveClaimed { get; }

    public string OutboxHolds { get; }

    public string ReadInbox { get; }

    public string ReplaceInboxHash { get; }

    public string LoadSaga { get; }

    public string UpdateSaga { get; }

    public string GetQuarantine { get; }

    public string ResolveQuarantine { get; }

    public const string QuarantineColumns = "quarantine_id, tenant, consumer, message_id, reason, description, delivery_count, envelope, payload, quarantined_at, status, resolved_at, resolved_by, resolution_note";

    public string ReadReceipt { get; }

    public string CompleteReceipt { get; }

    public const string RecurringColumns = "name, schedule, next_due, last_fired_due, version";

    public string ReadRecurring { get; }

    public string AdvanceRecurring { get; }

    public string RenewLease { get; }

    public string ReleaseLease { get; }

    public abstract string RecordInbox { get; }

    public abstract string InsertSaga { get; }

    public abstract string AcquireLease { get; }

    public abstract string PurgeSagas { get; }

    public abstract string AddQuarantine { get; }

    /// <summary>
    /// Takes a receipt key that is free or expired, and affects one row when it did. It waits for an open transaction that holds the key.
    /// Parameters: tenant, scope, key, hash, expires, now.
    /// </summary>
    public abstract string ClaimReceipt { get; }

    /// <summary>Creates a schedule, or replaces it when its text changed. Parameters: name, schedule, due.</summary>
    public abstract string SyncRecurring { get; }

    /// <summary>Reads the clock of the database server.</summary>
    public abstract string StoreTime { get; }

    /// <summary>Counts the unsent due rows and finds the earliest due time, ignoring rows an open transaction is still writing. Parameter: now.</summary>
    public abstract string OutboxBacklog { get; }

    /// <summary>
    /// Lists quarantine records, oldest first, in the column order of <see cref="QuarantineColumns"/>. Parameters: consumer, reason, status
    /// (each may be null), max, and content, which when false returns empty envelopes and payloads so a listing reads no blobs.
    /// </summary>
    public abstract string ListQuarantine { get; }

    // Retention. Each statement deletes at most @max rows older than @cutoff and skips rows another statement has locked, so two
    // instances take different rows instead of waiting for each other or counting a row twice.
    public abstract string DeleteSentOutbox { get; }

    public abstract string DeleteInbox { get; }

    public abstract string DeleteResolvedQuarantine { get; }

    /// <summary>Deletes at most @max receipts whose time has passed at @now.</summary>
    public abstract string DeleteExpiredReceipts { get; }

    /// <summary>Records the schema version when none is recorded yet.</summary>
    public abstract string StampVersion { get; }

    /// <summary>
    /// The owner row of this store in <c>schema_version</c>. The PostgreSQL ADO.NET store uses the same default schema and the same
    /// function and trigger names with a different layout, so a schema belongs to one store: each stamps its owner row and refuses a
    /// schema that holds the other's (ADR M15). The version row stays <c>messaging</c>.
    /// </summary>
    public const string OwnerComponent = "store.efcore";

    public const string AdoOwnerComponent = "store.npgsql";

    public string ReadVersion => $"SELECT version FROM {S}.schema_version WHERE component = 'messaging'";

    /// <summary>
    /// Prepares a statement whose affected-row count is read. A session with NOCOUNT on, set by the server, the login or the application,
    /// reports no count, so a store that decides by it would misread what happened.
    /// </summary>
    public virtual string Counted(string statement) => statement;

    /// <summary>A scalar that is true when the schema has the table, so a query on it is safe.</summary>
    public abstract string TableExists(string table);

    /// <summary>Counts the owner rows of the PostgreSQL ADO.NET store in this schema, which the EF Core store must not share.</summary>
    public string CountAdoOwner => $"SELECT count(*) FROM {S}.schema_version WHERE component = '{AdoOwnerComponent}'";

    protected string S { get; }

    public static StoreDialect For(string? providerName, string schema) => providerName switch
    {
        PostgreSqlProvider => new PostgreSqlDialect(schema),
        SqlServerProvider => new SqlServerDialect(schema),
        _ => throw new NotSupportedException($"The EF Core store supports the PostgreSQL ('{PostgreSqlProvider}') and SQL Server ('{SqlServerProvider}') providers; this context uses '{providerName}'. Use one of those providers for the context that holds your business data."),
    };

    public static StoreDialect For(EfCoreStoreProvider provider, string schema) => provider switch
    {
        EfCoreStoreProvider.PostgreSql => new PostgreSqlDialect(schema),
        EfCoreStoreProvider.SqlServer => new SqlServerDialect(schema),
        _ => throw new ArgumentOutOfRangeException(nameof(provider)),
    };

    /// <summary>Checks that a schema name is a plain identifier, so it is safe to place in SQL.</summary>
    public static void ValidateSchema(string schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (!IdentifierPattern().IsMatch(schema))
        {
            throw new ArgumentException("The schema name must start with a letter or underscore and contain only letters, digits and underscores (at most 63 characters).", nameof(schema));
        }
    }

    /// <summary>The DDL script: idempotent, safe to run on every start and from several instances at once.</summary>
    public abstract string Script();

    /// <summary>Builds the command that serializes concurrent schema creation, held until the transaction ends.</summary>
    public abstract DbCommand SchemaLock(DbConnection connection, DbTransaction transaction);

    /// <summary>Claims due rows of one shard and returns them in sequence order.</summary>
    public abstract Task<List<ClaimedOutboxMessage>> ClaimAsync(DbConnection connection, OutboxClaim claim, DateTimeOffset now, CancellationToken ct);

    /// <summary>The statement that marks rows sent, for <paramref name="count"/> ids.</summary>
    public string MarkSent(int count) =>
        $"UPDATE {S}.outbox SET status = 1, claim_until = NULL, sent_at = @sent WHERE message_id IN ({IdList(count)}) AND claim_fence = @fence AND status = 0";

    /// <summary>The statement that releases claimed rows and counts the failed attempt, for <paramref name="count"/> ids.</summary>
    public string Release(int count) =>
        $"UPDATE {S}.outbox SET claim_until = @now, attempts = attempts + 1, last_error = @failure WHERE message_id IN ({IdList(count)}) AND claim_fence = @fence AND status = 0";

    /// <summary>The statement that marks rows sent, for <paramref name="count"/> sequences.</summary>
    public string MarkSentBySequence(int count) =>
        $"UPDATE {S}.outbox SET status = 1, claim_until = NULL, sent_at = @sent WHERE sequence IN ({ParameterList("sequence", count)}) AND claim_fence = @fence AND status = 0";

    /// <summary>The statement that releases claimed rows and counts the failed attempt, for <paramref name="count"/> sequences.</summary>
    public string ReleaseBySequence(int count) =>
        $"UPDATE {S}.outbox SET claim_until = @now, attempts = attempts + 1, last_error = @failure WHERE sequence IN ({ParameterList("sequence", count)}) AND claim_fence = @fence AND status = 0";

    /// <summary>Lists due schedules, earliest first, of any name when <paramref name="names"/> is zero. Parameters: now, max, id0 and so on.</summary>
    public string ListDueRecurring(int names) =>
        $"SELECT {RecurringColumns} FROM {S}.recurring WHERE next_due <= @now{(names == 0 ? string.Empty : $" AND name IN ({IdList(names)})")} ORDER BY next_due, name OFFSET 0 ROWS FETCH NEXT @max ROWS ONLY";

    public static IEnumerable<(int Start, int Count)> Chunks(int total)
    {
        for (var start = 0; start < total; start += MaxIdsPerStatement)
        {
            yield return (start, Math.Min(MaxIdsPerStatement, total - start));
        }
    }

    protected static string IdList(int count) => ParameterList("id", count);

    private static string ParameterList(string prefix, int count)
    {
        var text = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            text.Append(i == 0 ? "@" : ", @").Append(prefix).Append(i.ToString(CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }

    // The column order is the order of the SELECT or RETURNING/OUTPUT list in each dialect's claim statement.
    protected static async Task<List<ClaimedOutboxMessage>> ReadClaimedAsync(DbDataReader reader, CancellationToken ct)
    {
        var rows = new List<ClaimedOutboxMessage>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            // A committed row always has a sequence. Null means the step that assigns it did not run: the PostgreSQL trigger was
            // disabled, or on SQL Server the transaction committed outside EF Core or on a context without UseSinewMessaging().
            // Sending such a row would break ordering, so stop loudly.
            if (reader.IsDBNull(12))
            {
                throw new InvalidOperationException($"Outbox row {reader.GetString(0)} has no sequence. On PostgreSQL the outbox_assign_sequence trigger must be enabled in every session that stages messages. On SQL Server every transaction that stages messages must commit through EF Core, or through a store transaction, on a DbContext configured with UseSinewMessaging(). Fix the cause, then assign sequences to the rows that lack one (see the EF Core store guide).");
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

        // Neither UPDATE ... RETURNING nor UPDATE ... OUTPUT promises an order, and the relay sends in sequence order, which is commit order.
        rows.Sort(static (a, b) => a.Sequence.CompareTo(b.Sequence));
        return rows;
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,62}\z")]
    private static partial Regex IdentifierPattern();
}
