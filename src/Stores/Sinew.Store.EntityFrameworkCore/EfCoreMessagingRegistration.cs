using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;

namespace Sinew.Store.EntityFrameworkCore;

/// <summary>Registers the EF Core store with the messaging builder.</summary>
public static class EfCoreMessagingRegistration
{
    /// <summary>
    /// Keeps the outbox, inbox, saga state and relay leases in the database of <typeparamref name="TContext"/>, which must be
    /// registered with <c>AddDbContext</c> (or <c>AddDbContextPool</c>) on the SQL Server or PostgreSQL provider and map the tables with
    /// <see cref="SinewModelBuilderExtensions.AddSinewMessaging"/>. Create the tables with <see cref="EfCoreSchema.EnsureAsync"/>. To
    /// commit events with your own writes, join the context with <see cref="EfCoreMessageStore{TContext}.Join"/> and make it current
    /// with <see cref="StoreTransactionAccessor.Use"/>.
    /// </summary>
    /// <typeparam name="TContext">The application's context type.</typeparam>
    /// <param name="builder">The messaging builder.</param>
    /// <returns>The same builder.</returns>
    public static SinewMessagingBuilder UseEntityFrameworkCore<TContext>(this SinewMessagingBuilder builder)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddSingleton(sp => new EfCoreMessageStore<TContext>(sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<IMessageStore>(static sp => sp.GetRequiredService<EfCoreMessageStore<TContext>>());
        return builder;
    }
}
