using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sinew.Store.PostgreSql;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

/// <summary>
/// A schema belongs to one store: each stamps its own owner row in <c>schema_version</c> and refuses a schema that holds the other's.
/// The script also upgrades a table created before the quarantine audit columns existed (ADR M15).
/// </summary>
public abstract class SchemaOwnershipTests(ITestDatabase database)
{
    private string Quote(string schema) => database.Provider == EfCoreStoreProvider.PostgreSql ? $"\"{schema}\"" : $"[{schema}]";

    [Fact]
    public async Task Ensure_stamps_the_EF_Core_owner_row_and_never_the_ADO_store_owner_row()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using var scope = env.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();

        Assert.Equal(1, await CountAsync(db, env.Schema, "store.efcore"));
        Assert.Equal(0, await CountAsync(db, env.Schema, "store.npgsql"));
        Assert.Equal(1, await CountAsync(db, env.Schema, "messaging"));
    }

    [Fact]
    public async Task Ensure_refuses_a_schema_that_the_PostgreSQL_ADO_store_already_uses()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using var scope = env.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();
        var now = database.Provider == EfCoreStoreProvider.PostgreSql ? "now()" : "SYSDATETIMEOFFSET()";
#pragma warning disable EF1002 // Generated schema name.
        await db.Database.ExecuteSqlRawAsync($"INSERT INTO {Quote(env.Schema)}.schema_version (component, version, applied_at) VALUES ('store.npgsql', 3, {now})", TestEnvironment.Ct);
#pragma warning restore EF1002

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await EfCoreSchema.EnsureAsync(db, TimeProvider.System, TestEnvironment.Ct));

        Assert.Contains("PostgreSQL store", failure.Message, StringComparison.Ordinal);
        Assert.Contains(env.Schema, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_script_adds_the_quarantine_audit_columns_to_a_table_created_without_them()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using var scope = env.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();
        var quarantine = $"{Quote(env.Schema)}.quarantine";
        var drop = database.Provider == EfCoreStoreProvider.PostgreSql
            ? $"ALTER TABLE {quarantine} DROP COLUMN resolved_by, DROP COLUMN resolution_note"
            : $"ALTER TABLE {quarantine} DROP COLUMN resolved_by, resolution_note";
#pragma warning disable EF1002 // Generated schema name and script.
        await db.Database.ExecuteSqlRawAsync(drop, TestEnvironment.Ct);

        await db.Database.ExecuteSqlRawAsync(EfCoreSchema.Script(database.Provider, env.Schema), TestEnvironment.Ct);
        await db.Database.ExecuteSqlRawAsync(EfCoreSchema.Script(database.Provider, env.Schema), TestEnvironment.Ct);

        Assert.Equal(0, Convert.ToInt32(await ScalarAsync(db, $"SELECT count(resolved_by) + count(resolution_note) FROM {quarantine}"), CultureInfo.InvariantCulture));
#pragma warning restore EF1002
    }

    private async Task<int> CountAsync(DbContext db, string schema, string component) =>
        Convert.ToInt32(await ScalarAsync(db, $"SELECT count(*) FROM {Quote(schema)}.schema_version WHERE component = '{component}'"), CultureInfo.InvariantCulture);

    private static async Task<object?> ScalarAsync(DbContext db, string sql)
    {
        await db.Database.OpenConnectionAsync(TestEnvironment.Ct);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(TestEnvironment.Ct);
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlSchemaOwnershipTests(PostgresFixture database) : SchemaOwnershipTests(database);

[Trait("Category", "Integration")]
public sealed class SqlServerSchemaOwnershipTests(SqlServerFixture database) : SchemaOwnershipTests(database);

/// <summary>The ADO store's layout has no <c>stage_ordinal</c>, so the EF Core script cannot run on it and the refusal has to come first.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlAdoSchemaTests(PostgresFixture database)
{
    [Fact]
    public async Task Ensure_names_the_PostgreSQL_ADO_store_on_a_schema_that_store_created_and_changes_nothing()
    {
        if (database.Unavailable is { } reason)
        {
            Assert.Skip(reason);
        }

        var schema = "t_" + Guid.NewGuid().ToString("N")[..16];
        await using var dataSource = NpgsqlDataSource.Create(database.ConnectionString);
        await PostgreSqlSchema.EnsureAsync(dataSource, schema, TimeProvider.System, TestEnvironment.Ct);
        var options = new DbContextOptionsBuilder<TestDb>();
        database.Use(options).UseSinewMessaging().ReplaceService<IModelCacheKeyFactory, SchemaModelCacheKeyFactory>();
        await using var db = new TestDb(options.Options, new TestSchema(schema));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await EfCoreSchema.EnsureAsync(db, TimeProvider.System, TestEnvironment.Ct));

        Assert.Contains("PostgreSQL store", failure.Message, StringComparison.Ordinal);
        Assert.Contains(schema, failure.Message, StringComparison.Ordinal);
        await using var command = dataSource.CreateCommand($"SELECT count(*) FROM \"{schema}\".schema_version WHERE component = 'store.efcore'");
        Assert.Equal(0L, Convert.ToInt64(await command.ExecuteScalarAsync(TestEnvironment.Ct), CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task The_PostgreSQL_ADO_store_names_the_EF_Core_store_on_a_schema_that_store_created()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using var dataSource = NpgsqlDataSource.Create(database.ConnectionString);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await PostgreSqlSchema.EnsureAsync(dataSource, env.Schema, TimeProvider.System, TestEnvironment.Ct));

        Assert.Contains("EF Core store", failure.Message, StringComparison.Ordinal);
        Assert.Contains(env.Schema, failure.Message, StringComparison.Ordinal);
    }

    // One key for both installers: if either took another, the two could run their scripts on one schema at the same time.
    private const long SchemaLockKey = 0x5149_4E45_5701;

    [Fact]
    public async Task The_EF_Core_Ensure_waits_for_the_schema_lock()
    {
        await EnsureWaitsForLockAsync((dataSource, schema) =>
        {
            var options = new DbContextOptionsBuilder<TestDb>();
            database.Use(options).UseSinewMessaging().ReplaceService<IModelCacheKeyFactory, SchemaModelCacheKeyFactory>();
            var db = new TestDb(options.Options, new TestSchema(schema));
            return EfCoreSchema.EnsureAsync(db, TimeProvider.System, TestEnvironment.Ct);
        });
    }

    [Fact]
    public async Task The_PostgreSQL_ADO_Ensure_waits_for_the_schema_lock()
    {
        await EnsureWaitsForLockAsync((dataSource, schema) => PostgreSqlSchema.EnsureAsync(dataSource, schema, TimeProvider.System, TestEnvironment.Ct));
    }

    private async Task EnsureWaitsForLockAsync(Func<NpgsqlDataSource, string, Task> ensureSchema)
    {
        if (database.Unavailable is { } reason)
        {
            Assert.Skip(reason);
        }

        var schema = "t_" + Guid.NewGuid().ToString("N")[..16];
        await using var dataSource = NpgsqlDataSource.Create(database.ConnectionString);
        await using var holder = await dataSource.OpenConnectionAsync(TestEnvironment.Ct);
        await using var holding = await holder.BeginTransactionAsync(TestEnvironment.Ct);
        await using (var take = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", holder, holding))
        {
            take.Parameters.AddWithValue("key", SchemaLockKey);
            await take.ExecuteNonQueryAsync(TestEnvironment.Ct);
        }

        var ensure = ensureSchema(dataSource, schema);

        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestEnvironment.Ct);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        var waiting = false;
        while (!waiting && !ensure.IsCompleted)
        {
            await using var probe = dataSource.CreateCommand(
                "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND classid = @hi AND objid = @lo AND objsubid = 1");
            probe.Parameters.AddWithValue("hi", (long)(SchemaLockKey >> 32));
            probe.Parameters.AddWithValue("lo", (long)(SchemaLockKey & 0xFFFF_FFFF));
            waiting = Convert.ToInt64(await probe.ExecuteScalarAsync(guard.Token), CultureInfo.InvariantCulture) > 0;
            await Task.Delay(20, guard.Token);
        }

        Assert.True(waiting, "EnsureAsync finished without waiting for the schema lock.");
        await holding.CommitAsync(TestEnvironment.Ct);
        await ensure;
    }
}
