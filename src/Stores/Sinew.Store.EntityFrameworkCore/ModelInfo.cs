using System;
using Microsoft.EntityFrameworkCore;

namespace Sinew.Store.EntityFrameworkCore;

/// <summary>Reads what the application's model says about the Sinew tables, so the schema name is written once, in <c>AddSinewMessaging</c>.</summary>
internal static class ModelInfo
{
    public static StoreDialect DialectOf(DbContext context)
    {
        var outbox = context.Model.FindEntityType(typeof(OutboxRow))
            ?? throw new InvalidOperationException($"{context.GetType().Name} does not map the Sinew tables. Call modelBuilder.AddSinewMessaging() in OnModelCreating.");
        return StoreDialect.For(context.Database.ProviderName, outbox.GetSchema() ?? EfCoreSchema.DefaultSchema);
    }
}
