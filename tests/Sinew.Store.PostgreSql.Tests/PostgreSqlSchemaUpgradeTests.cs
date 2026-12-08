using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>
/// The schema script is the upgrade path: a database created by an earlier build of schema version 3 gets the columns retention and the
/// quarantine audit trail need, without a version bump and without losing rows.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlSchemaUpgradeTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Ensure_adds_the_retention_and_audit_columns_to_tables_created_before_them()
    {
        await using var dataSource = postgres.CreateDataSource();
        var schema = PostgresFixture.NewSchema();
        await ExecuteAsync(dataSource, OldTables(schema));
        await ExecuteAsync(dataSource, $"INSERT INTO \"{schema}\".quarantine (quarantine_id, consumer, reason, delivery_count, envelope, payload, quarantined_at, status) VALUES ('q-old', 'inventory', 'NoHandler', 1, '\\x01', '\\x02', now(), 0)");

        await PostgreSqlSchema.EnsureAsync(dataSource, schema, TimeProvider.System, Ct);
        await PostgreSqlSchema.EnsureAsync(dataSource, schema, TimeProvider.System, Ct);

        var columns = await ColumnsAsync(dataSource, schema);
        Assert.Contains(("outbox", "sent_at"), columns);
        Assert.Contains(("quarantine", "resolved_by"), columns);
        Assert.Contains(("quarantine", "resolution_note"), columns);
        Assert.Equal(1L, await ScalarAsync(dataSource, $"SELECT count(*) FROM \"{schema}\".quarantine WHERE quarantine_id = 'q-old'"));
    }

    [Fact]
    public async Task Rows_sent_before_the_sent_at_column_existed_are_retained_by_their_due_time()
    {
        await using var dataSource = postgres.CreateDataSource();
        var schema = PostgresFixture.NewSchema();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        await ExecuteAsync(dataSource, OldTables(schema));
        await ExecuteAsync(dataSource, $"INSERT INTO \"{schema}\".outbox (message_id, message_type, contract_version, destination, shard, envelope, payload, payload_hash, due_at, status, sequence) VALUES ('m-old', 'OrderPlaced', 1, 'orders', 0, '\\x01', '\\x02', '\\x03', '2026-01-01T00:00:00Z', 1, 1)");
        await PostgreSqlSchema.EnsureAsync(dataSource, schema, time, Ct);
        var store = new PostgreSqlMessageStore(dataSource, time, new PostgreSqlStoreOptions { Schema = schema });

        var deleted = await store.DeleteSentOutboxAsync(TimeSpan.FromDays(30), 10, Ct);

        Assert.Equal(1, deleted);
    }

    // The layout of the tables before retention: the outbox without sent_at, the quarantine without resolved_by and resolution_note.
    private static string OldTables(string schema) => $"""
        CREATE SCHEMA "{schema}";
        CREATE TABLE "{schema}".schema_version (component text PRIMARY KEY, version integer NOT NULL, applied_at timestamptz NOT NULL);
        INSERT INTO "{schema}".schema_version VALUES ('messaging', 3, now());
        CREATE SEQUENCE "{schema}".outbox_sequence;
        CREATE TABLE "{schema}".outbox (
            sequence bigint NULL, message_id text NOT NULL, tenant text NOT NULL DEFAULT '', message_type text NOT NULL,
            contract_version integer NOT NULL, destination text NOT NULL, topic text NULL, ordering_key text NULL, shard integer NOT NULL,
            envelope bytea NOT NULL, payload bytea NOT NULL, payload_hash bytea NOT NULL, due_at timestamptz NOT NULL,
            status smallint NOT NULL DEFAULT 0, claim_owner text NULL, claim_fence bigint NULL, claim_until timestamptz NULL,
            attempts integer NOT NULL DEFAULT 0, last_error text NULL,
            CONSTRAINT outbox_message_unique UNIQUE (tenant, message_id), CONSTRAINT outbox_sequence_unique UNIQUE (sequence));
        CREATE TABLE "{schema}".quarantine (
            quarantine_id text PRIMARY KEY, tenant text NOT NULL DEFAULT '', consumer text NOT NULL, message_id text NULL, reason text NOT NULL,
            description text NULL, delivery_count integer NOT NULL, envelope bytea NOT NULL, payload bytea NOT NULL,
            quarantined_at timestamptz NOT NULL, status smallint NOT NULL DEFAULT 0, resolved_at timestamptz NULL);
        """;

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<object?> ScalarAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        return await command.ExecuteScalarAsync(Ct);
    }

    private static async Task<HashSet<(string Table, string Column)>> ColumnsAsync(NpgsqlDataSource dataSource, string schema)
    {
        var found = new HashSet<(string, string)>();
        await using var command = dataSource.CreateCommand($"SELECT table_name, column_name FROM information_schema.columns WHERE table_schema = '{schema}'");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            found.Add((reader.GetString(0), reader.GetString(1)));
        }

        return found;
    }
}
