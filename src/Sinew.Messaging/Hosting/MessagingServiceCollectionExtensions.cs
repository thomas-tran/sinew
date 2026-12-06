using System;
using System.Diagnostics.Metrics;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Sinew.Infrastructure;

namespace Sinew.Messaging;

/// <summary>Registers Sinew messaging with dependency injection.</summary>
public static class MessagingServiceCollectionExtensions
{
    /// <summary>
    /// Makes <c>PublishAsync</c> stage integration events in the outbox and registers what moves them: the contract allowlist,
    /// serializer, stager and relay. Call it once, after <c>AddSinew()</c>. It does not start the relay: run
    /// <see cref="OutboxRelay.RunAsync"/> from a hosted service (a consumer host is planned).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Chooses the store and transport and registers contracts.</param>
    /// <returns>The same collection.</returns>
    /// <exception cref="InvalidOperationException">Messaging was already added, or the configuration has no store or no transport.</exception>
    public static IServiceCollection AddSinewMessaging(this IServiceCollection services, Action<SinewMessagingBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        if (services.Any(d => d.ServiceType == typeof(MessageStager)))
        {
            throw new InvalidOperationException("AddSinewMessaging was already called. Configure the store, transport and contracts in one call.");
        }

        var builder = new SinewMessagingBuilder(services);
        configure(builder);
        RequireRegistered<IMessageStore>(services, "a store: call UseInMemoryStore() or UsePostgreSql(...)");
        RequireRegistered<ITransport>(services, "a transport: call UseInMemoryTransport(). Without one, staged messages would never leave the outbox");

        var contracts = builder.BuildContracts();
        var relayOptions = builder.BuildRelayOptions();
        var serializerOptions = new MessageSerializerOptions();
        if (builder.ServiceName is { } serviceName)
        {
            serializerOptions.ServiceName = serviceName;
        }

        var stagerOptions = new MessageStagerOptions { Shards = builder.Shards };
        var recurringDefinitions = builder.BuildRecurring();
        var recurringOptions = builder.BuildRecurringOptions();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(contracts);
        services.AddSingleton(sp => new MessageSerializer(sp.GetRequiredService<ContractRegistry>(), sp.GetRequiredService<TimeProvider>(), serializerOptions));
        services.AddSingleton(sp => new MessageStager(sp.GetRequiredService<MessageSerializer>(), stagerOptions));
        services.AddSingleton(sp => new MessagingTelemetry(sp.GetService<IMeterFactory>()));
        services.AddSingleton(sp => new OutboxRelay(
            sp.GetRequiredService<IMessageStore>(),
            sp.GetRequiredService<ITransport>(),
            sp.GetRequiredService<TimeProvider>(),
            relayOptions,
            sp.GetService<IMeterFactory>(),
            sp.GetService<ILogger<OutboxRelay>>()));
        services.AddScoped<StoreTransactionAccessor>();
        // Transient: the scheduler keeps no state of its own, so each resolution is as good as another process's instance.
        services.AddTransient(sp => new RecurringScheduler(
            sp.GetRequiredService<IMessageStore>(),
            sp.GetRequiredService<MessageStager>(),
            sp.GetRequiredService<MessageSerializer>(),
            sp.GetRequiredService<TimeProvider>(),
            recurringOptions,
            recurringDefinitions,
            sp.GetService<IMeterFactory>(),
            sp.GetService<ILogger<RecurringScheduler>>()));
        services.AddSingleton(builder.BuildIdempotencyOptions());
        services.AddScoped(sp => new IdempotentExecutor(
            sp.GetRequiredService<IMessageStore>(),
            sp.GetRequiredService<StoreTransactionAccessor>(),
            sp.GetRequiredService<ICallerContextAccessor>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IdempotencyOptions>(),
            sp.GetRequiredService<MessagingTelemetry>()));
        services.AddScoped<ScopeTransactions>();
        services.AddScoped<IIntegrationEventPublisher, OutboxIntegrationEventPublisher>();
        services.AddScoped<IMessageScheduler, OutboxMessageScheduler>();
        return services;
    }

    private static void RequireRegistered<T>(IServiceCollection services, string what)
    {
        if (!services.Any(d => d.ServiceType == typeof(T)))
        {
            throw new InvalidOperationException($"Messaging needs {what}.");
        }
    }
}
