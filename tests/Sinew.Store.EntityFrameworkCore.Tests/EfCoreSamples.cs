using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Sinew.Messaging;
using Sinew.Store.EntityFrameworkCore;

namespace Sinew.Store.EntityFrameworkCore.Tests;

// Compiled so the guide page can show them. Nothing here runs; it only has to build against the public API.
internal static class EfCoreSamples
{
    // #region options
    internal static DbContextOptionsBuilder Configure(DbContextOptionsBuilder options, string connectionString) =>
        options
            .UseSqlServer(connectionString)
            .UseSinewMessaging();
    // #endregion options

    // #region share-context
    internal static void Register(SinewMessagingBuilder messaging) =>
        messaging.UseEntityFrameworkCore<TestDb>(store => store.ShareContextWithHandlers = true);
    // #endregion share-context
}

// #region migration
// A migration that creates the Sinew tables. The script is idempotent, so running it again is harmless.
public partial class AddSinewMessaging : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql(EfCoreSchema.Script(EfCoreStoreProvider.SqlServer, "shop"));

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The store never drops its tables: they hold messages that have not been sent yet.
    }
}
// #endregion migration
