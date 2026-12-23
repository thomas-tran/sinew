using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

public sealed class UnmappedDb(DbContextOptions<UnmappedDb> options) : DbContext(options);

/// <summary>The schema story: an idempotent script owned by the store, a model that agrees with it, and clear failures when the setup is wrong.</summary>
public abstract class SchemaTests(ITestDatabase database)
{
    [Fact]
    public async Task Ensure_can_run_again_and_from_several_instances_at_once()
    {
        await using var env = await TestEnvironment.CreateAsync(database);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            await using var scope = env.Services.CreateAsyncScope();
            await EfCoreSchema.EnsureAsync(scope.ServiceProvider.GetRequiredService<TestDb>(), TimeProvider.System, TestEnvironment.Ct);
        }, TestEnvironment.Ct)));

        await using var check = env.Services.CreateAsyncScope();
        var db = check.ServiceProvider.GetRequiredService<TestDb>();
        Assert.Equal(1, await CountVersionRowsAsync(db, env.Schema));
    }

    [Fact]
    public async Task The_store_reads_the_clock_of_the_server_with_its_offset()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        var store = env.Services.GetRequiredService<EfCoreMessageStore<TestDb>>();

        var first = await ((IStoreClock)store).GetStoreTimeAsync(TestEnvironment.Ct);
        var second = await ((IStoreClock)store).GetStoreTimeAsync(TestEnvironment.Ct);

        // The server is on this machine or in a container on it. The tolerance is below the smallest step between time zones, so a lost offset fails.
        Assert.InRange(first, DateTimeOffset.UtcNow.AddMinutes(-14), DateTimeOffset.UtcNow.AddMinutes(14));
        Assert.True(second >= first);
    }

    [Fact]
    public async Task The_script_alone_is_idempotent_so_it_can_run_inside_a_migration()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using var scope = env.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();
        var script = EfCoreSchema.Script(database.Provider, env.Schema);

#pragma warning disable EF1002 // The script is generated text with a validated schema name; there is nothing to parameterize.
        await db.Database.ExecuteSqlRawAsync(script, TestEnvironment.Ct);
        await db.Database.ExecuteSqlRawAsync(script, TestEnvironment.Ct);
#pragma warning restore EF1002

        Assert.Equal(1, await CountVersionRowsAsync(db, env.Schema));
    }

    [Fact]
    public async Task The_model_reads_every_column_of_every_table_the_script_creates()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using var scope = env.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();

        // A column that the script lacks or names differently makes the SELECT fail, so the model cannot drift from the DDL unnoticed.
        Assert.Empty(await db.Set<OutboxRow>().AsNoTracking().ToListAsync(TestEnvironment.Ct));
        Assert.Empty(await db.Set<InboxRow>().AsNoTracking().ToListAsync(TestEnvironment.Ct));
        Assert.Empty(await db.Set<QuarantineRow>().AsNoTracking().ToListAsync(TestEnvironment.Ct));
        Assert.Empty(await db.Set<SagaRow>().AsNoTracking().ToListAsync(TestEnvironment.Ct));
        Assert.Empty(await db.Set<ReceiptRow>().AsNoTracking().ToListAsync(TestEnvironment.Ct));
        Assert.Empty(await db.Set<RecurringRow>().AsNoTracking().ToListAsync(TestEnvironment.Ct));
        Assert.Empty(await db.Set<LeaseRow>().AsNoTracking().ToListAsync(TestEnvironment.Ct));
    }

    [Fact]
    public async Task A_database_with_a_newer_schema_version_is_refused()
    {
        await using var env = await TestEnvironment.CreateAsync(database);
        await using var scope = env.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDb>();
        var quoted = database.Provider == EfCoreStoreProvider.PostgreSql ? $"\"{env.Schema}\"" : $"[{env.Schema}]";
#pragma warning disable EF1002 // Generated schema name.
        await db.Database.ExecuteSqlRawAsync($"UPDATE {quoted}.schema_version SET version = 99", TestEnvironment.Ct);
#pragma warning restore EF1002

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await EfCoreSchema.EnsureAsync(db, TimeProvider.System, TestEnvironment.Ct));

        Assert.Contains("version 99", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Joining_a_context_that_does_not_map_the_tables_says_how_to_fix_it()
    {
        await using var env = await TestEnvironment.CreateAsync(database, new FakeTimeProvider(DateTimeOffset.UtcNow), services =>
            services.AddDbContext<UnmappedDb>(options => database.Use(options)));
        await using var scope = env.Services.CreateAsyncScope();
        var store = new EfCoreMessageStore<UnmappedDb>(env.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);

        var failure = Assert.Throws<InvalidOperationException>(() => store.Join(scope.ServiceProvider.GetRequiredService<UnmappedDb>()));

        Assert.Contains("AddSinewMessaging", failure.Message, StringComparison.Ordinal);
    }

    private async Task<int> CountVersionRowsAsync(DbContext db, string schema)
    {
        var quoted = database.Provider == EfCoreStoreProvider.PostgreSql ? $"\"{schema}\"" : $"[{schema}]";
        await using var command = db.Database.GetDbConnection().CreateCommand();
        await db.Database.OpenConnectionAsync(TestEnvironment.Ct);
        command.CommandText = $"SELECT count(*) FROM {quoted}.schema_version WHERE component = 'messaging'";
        return Convert.ToInt32(await command.ExecuteScalarAsync(TestEnvironment.Ct), System.Globalization.CultureInfo.InvariantCulture);
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlSchemaTests(PostgresFixture database) : SchemaTests(database);

[Trait("Category", "Integration")]
public sealed class SqlServerSchemaTests(SqlServerFixture database) : SchemaTests(database)
{
    [Fact]
    public async Task Joining_on_SQL_Server_without_UseSinewMessaging_fails_before_any_row_is_staged()
    {
        if (database.Unavailable is { } reason)
        {
            Assert.Skip(reason);
        }

        var services = new ServiceCollection();
        services.AddSingleton(new TestSchema("t_unused"));
        services.AddDbContext<TestDb>(options => database.Use(options).ReplaceService<IModelCacheKeyFactory, SchemaModelCacheKeyFactory>());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var store = new EfCoreMessageStore<TestDb>(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);

        var failure = Assert.Throws<InvalidOperationException>(() => store.Join(scope.ServiceProvider.GetRequiredService<TestDb>()));

        Assert.Contains("UseSinewMessaging", failure.Message, StringComparison.Ordinal);
    }
}

/// <summary>Checks that need no database.</summary>
public sealed class DialectTests
{
    [Fact]
    public void An_unsupported_provider_is_refused_and_the_message_lists_the_supported_ones()
    {
        var failure = Assert.Throws<NotSupportedException>(() => StoreDialect.For("Microsoft.EntityFrameworkCore.Sqlite", "sinew"));

        Assert.Contains("PostgreSQL", failure.Message, StringComparison.Ordinal);
        Assert.Contains("SQL Server", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sinew; DROP TABLE x")]
    [InlineData("1abc")]
    [InlineData("a-b")]
    [InlineData("")]
    public void A_schema_name_that_is_not_a_plain_identifier_is_refused(string schema)
    {
        Assert.Throws<ArgumentException>(() => EfCoreSchema.Script(EfCoreStoreProvider.PostgreSql, schema));
        Assert.Throws<ArgumentException>(() => EfCoreSchema.Script(EfCoreStoreProvider.SqlServer, schema));
        Assert.Throws<ArgumentException>(() => new ModelBuilder().AddSinewMessaging(schema));
    }
}
