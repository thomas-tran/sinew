using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Sinew.Store.EntityFrameworkCore.Tests;

// What "dotnet ef migrations add" puts in the designer file of the sample.
[DbContext(typeof(MigratedDb))]
[Migration("20261223000000_AddSinewMessaging")]
public partial class AddSinewMessaging;

public sealed class MigratedDb(DbContextOptions<MigratedDb> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddSinewMessaging("shop");
}

/// <summary>Runs the migration that the guide shows.</summary>
[Trait("Category", "Integration")]
public sealed class MigrationSampleTests(SqlServerFixture database)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_migration_creates_the_tables_and_leaves_the_version_to_EnsureAsync()
    {
        if (database.Unavailable is { } reason)
        {
            Assert.Skip(reason);
        }

        var useDatabase = database.NameMissingDatabase();
        await using var db = new MigratedDb((DbContextOptions<MigratedDb>)useDatabase(new DbContextOptionsBuilder<MigratedDb>()).UseSinewMessaging().Options);

        await db.Database.MigrateAsync(Ct);
        var tables = await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys.tables WHERE schema_id = SCHEMA_ID('shop')").SingleAsync(Ct);
        var versionAfterMigration = await CountVersionRowsAsync(db);
        await EfCoreSchema.EnsureAsync(db, TimeProvider.System, Ct);

        Assert.Equal(8, tables);
        Assert.Equal(0, versionAfterMigration);
        Assert.NotEqual(0, await CountVersionRowsAsync(db));
    }

    private static async Task<int> CountVersionRowsAsync(MigratedDb db) =>
        await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM shop.schema_version").SingleAsync(Ct);
}
