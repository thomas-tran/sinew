using System;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sinew.Messaging;

namespace Sinew.Store.PostgreSql;

/// <summary>Registers the PostgreSQL store with the messaging builder.</summary>
public static class PostgreSqlMessagingRegistration
{
    /// <summary>
    /// Keeps the outbox, inbox, saga state and relay leases in PostgreSQL. Create the tables once at start with
    /// <see cref="PostgreSqlSchema.EnsureAsync"/>. To commit events with your own writes, join your ADO.NET transaction with
    /// <see cref="PostgreSqlMessageStore.Join"/> and make it current with <see cref="StoreTransactionAccessor.Use"/>.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="dataSource">The database. You own it: the container does not dispose it.</param>
    /// <param name="configure">Changes the store options, for example the schema.</param>
    /// <returns>The same builder.</returns>
    public static SinewMessagingBuilder UsePostgreSql(this SinewMessagingBuilder builder, NpgsqlDataSource dataSource, Action<PostgreSqlStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        return builder.UsePostgreSql(_ => dataSource, configure);
    }

    /// <summary>
    /// Keeps the outbox, inbox, saga state and relay leases in PostgreSQL, using a data source taken from the container, for example the
    /// one the application already registered for its own queries. The container disposes it only if it created it.
    /// </summary>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="dataSource">Returns the database.</param>
    /// <param name="configure">Changes the store options, for example the schema.</param>
    /// <returns>The same builder.</returns>
    public static SinewMessagingBuilder UsePostgreSql(this SinewMessagingBuilder builder, Func<IServiceProvider, NpgsqlDataSource> dataSource, Action<PostgreSqlStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dataSource);

        var options = new PostgreSqlStoreOptions();
        configure?.Invoke(options);
        builder.Services.AddSingleton(sp => new PostgreSqlMessageStore(dataSource(sp), sp.GetRequiredService<TimeProvider>(), options));
        builder.Services.AddSingleton<IMessageStore>(static sp => sp.GetRequiredService<PostgreSqlMessageStore>());
        return builder;
    }
}
