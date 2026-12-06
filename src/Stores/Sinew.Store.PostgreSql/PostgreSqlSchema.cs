using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace Sinew.Store.PostgreSql;

/// <summary>
/// The PostgreSQL schema of the message store. The script is idempotent: every statement is <c>IF NOT EXISTS</c> and a
/// version row records what was applied, so running it on every start is safe, including from several instances at once.
/// </summary>
public static partial class PostgreSqlSchema
{
    /// <summary>The schema version this package writes and expects.</summary>
    public const int CurrentVersion = 1;

    /// <summary>The default schema name.</summary>
    public const string DefaultSchema = "sinew";

    // Serializes concurrent starters: two CREATE TABLE IF NOT EXISTS statements can still race on the catalog.
    private const long AdvisoryLockKey = 0x5149_4E45_5701;

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,62}$")]
    private static partial Regex IdentifierPattern();

    /// <summary>Checks that a schema name is a plain identifier, so it is safe to place in SQL.</summary>
    /// <param name="schema">The name.</param>
    /// <returns>The name, quoted for SQL.</returns>
    /// <exception cref="ArgumentException">The name is not a plain identifier.</exception>
    public static string Quote(string schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (!IdentifierPattern().IsMatch(schema))
        {
            throw new ArgumentException("The schema name must start with a letter or underscore and contain only letters, digits and underscores (at most 63 characters).", nameof(schema));
        }

        return "\"" + schema + "\"";
    }

    /// <summary>The DDL script for a schema, for review or for a migration tool. Safe to run repeatedly.</summary>
    /// <param name="schema">The schema name.</param>
    /// <returns>The script.</returns>
    public static string Script(string schema = DefaultSchema)
    {
        var s = Quote(schema);
        return string.Create(CultureInfo.InvariantCulture, $$"""
            CREATE SCHEMA IF NOT EXISTS {{s}};

            CREATE TABLE IF NOT EXISTS {{s}}.schema_version (
                component  text        PRIMARY KEY,
                version    integer     NOT NULL,
                applied_at timestamptz NOT NULL
            );

            -- One row per staged message. "sequence" orders rows within a shard. Rows stay after sending (status 1) until retention removes them.
            CREATE TABLE IF NOT EXISTS {{s}}.outbox (
                sequence         bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                message_id       uuid        NOT NULL,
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
                CONSTRAINT outbox_message_unique UNIQUE (tenant, message_id)
            );
            CREATE INDEX IF NOT EXISTS outbox_ready ON {{s}}.outbox (shard, sequence) WHERE status = 0;
            CREATE INDEX IF NOT EXISTS outbox_message_id ON {{s}}.outbox (message_id);

            -- One row per (tenant, consumer, message). The primary key is the dedupe check: a concurrent insert waits for the first transaction.
            CREATE TABLE IF NOT EXISTS {{s}}.inbox (
                tenant       text        NOT NULL DEFAULT '',
                consumer     text        NOT NULL,
                message_id   uuid        NOT NULL,
                payload_hash bytea       NOT NULL,
                handled_at   timestamptz NOT NULL,
                PRIMARY KEY (tenant, consumer, message_id)
            );

            CREATE TABLE IF NOT EXISTS {{s}}.saga (
                tenant               text        NOT NULL DEFAULT '',
                saga_type            text        NOT NULL,
                correlation_id       text        NOT NULL,
                id                   uuid        NOT NULL,
                version              integer     NOT NULL,
                status               smallint    NOT NULL DEFAULT 0,
                state_schema_version integer     NOT NULL DEFAULT 1,
                state                bytea       NOT NULL,
                recent_message_ids   uuid[]      NOT NULL DEFAULT '{}',
                timeout_id           uuid        NULL,
                timeout_generation   integer     NOT NULL DEFAULT 0,
                completed_at         timestamptz NULL,
                purge_after          timestamptz NULL,
                PRIMARY KEY (tenant, saga_type, correlation_id)
            );
            CREATE INDEX IF NOT EXISTS saga_purge ON {{s}}.saga (purge_after) WHERE status = 1;

            -- "fence" only ever grows: every new acquisition increments it, a renewal keeps it.
            CREATE TABLE IF NOT EXISTS {{s}}.lease (
                resource   text        PRIMARY KEY,
                owner      text        NOT NULL,
                fence      bigint      NOT NULL,
                expires_at timestamptz NOT NULL
            );
            """);
    }

    /// <summary>Creates or upgrades the schema. Safe to call on every start and from several instances at once.</summary>
    /// <param name="dataSource">The database.</param>
    /// <param name="schema">The schema name.</param>
    /// <param name="time">The clock for the applied-at timestamp.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task.</returns>
    /// <exception cref="InvalidOperationException">The database holds a newer schema version than this package knows.</exception>
    public static async Task EnsureAsync(NpgsqlDataSource dataSource, string schema, TimeProvider time, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(time);
        var script = Script(schema);
        var s = Quote(schema);

        var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction))
                {
                    lockCommand.Parameters.AddWithValue("key", AdvisoryLockKey);
                    await lockCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                using (var create = new NpgsqlCommand(script, connection, transaction))
                {
                    await create.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                using (var stamp = new NpgsqlCommand($"INSERT INTO {s}.schema_version (component, version, applied_at) VALUES ('messaging', @version, @now) ON CONFLICT (component) DO NOTHING", connection, transaction))
                {
                    stamp.Parameters.AddWithValue("version", CurrentVersion);
                    stamp.Parameters.AddWithValue("now", time.GetUtcNow());
                    await stamp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                using (var read = new NpgsqlCommand($"SELECT version FROM {s}.schema_version WHERE component = 'messaging'", connection, transaction))
                {
                    var found = (int)(await read.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
                    if (found > CurrentVersion)
                    {
                        throw new InvalidOperationException($"The database has message store schema version {found}; this package supports up to {CurrentVersion}. Upgrade the package.");
                    }
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
        }
    }
}
