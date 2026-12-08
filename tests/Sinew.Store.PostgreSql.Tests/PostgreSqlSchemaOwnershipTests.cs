using System;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Xunit;

namespace Sinew.Store.PostgreSql.Tests;

/// <summary>
/// The EF Core PostgreSQL store uses the same default schema, function and trigger names as this store but a different layout, so each
/// stamps its own owner row in <c>schema_version</c> and refuses a schema that holds the other's (ADR M15).
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlSchemaOwnershipTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Ensure_refuses_a_schema_that_the_EF_Core_store_already_uses()
    {
        await using var dataSource = postgres.CreateDataSource();
        var schema = PostgresFixture.NewSchema();
        await PostgreSqlSchema.EnsureAsync(dataSource, schema, TimeProvider.System, Ct);
        await using (var stamp = dataSource.CreateCommand($"INSERT INTO \"{schema}\".schema_version VALUES ('store.efcore', 1, now())"))
        {
            await stamp.ExecuteNonQueryAsync(Ct);
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await PostgreSqlSchema.EnsureAsync(dataSource, schema, TimeProvider.System, Ct));

        Assert.Contains("EF Core store", failure.Message, StringComparison.Ordinal);
        Assert.Contains(schema, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_start_leaves_the_trigger_function_of_the_other_store_as_it_was()
    {
        await using var dataSource = postgres.CreateDataSource();
        var schema = PostgresFixture.NewSchema();
        await ExecuteAsync(dataSource, $"CREATE SCHEMA \"{schema}\"; CREATE TABLE \"{schema}\".schema_version (component text PRIMARY KEY, version integer NOT NULL, applied_at timestamptz NOT NULL); INSERT INTO \"{schema}\".schema_version VALUES ('store.efcore', 1, now()); CREATE FUNCTION \"{schema}\".outbox_assign_sequence() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RETURN NULL; END $f$;");

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await PostgreSqlSchema.EnsureAsync(dataSource, schema, TimeProvider.System, Ct));

        await using var read = dataSource.CreateCommand($"SELECT prosrc FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = '{schema}' AND p.proname = 'outbox_assign_sequence'");
        Assert.DoesNotContain("nextval", (string)(await read.ExecuteScalarAsync(Ct))!, StringComparison.Ordinal);
    }

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
