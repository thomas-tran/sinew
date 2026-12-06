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
        if (contracts.FirstEncryptedContract is { } encrypted)
        {
            RequireRegistered<IMessageKeyProvider>(services, $"a key provider because contract '{encrypted}' is encrypted: call UseKeyProvider(...). Without one it could not be sent or read");
        }

        var relayOptions = builder.BuildRelayOptions();
        var serviceName = builder.ServiceName;

        var stagerOptions = new MessageStagerOptions { Shards = builder.Shards };

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(contracts);
        services.AddSingleton(sp =>
        {
            var serializerOptions = new MessageSerializerOptions { KeyProvider = sp.GetService<IMessageKeyProvider>() };
            if (serviceName is not null)
            {
                serializerOptions.ServiceName = serviceName;
            }

            return new MessageSerializer(sp.GetRequiredService<ContractRegistry>(), sp.GetRequiredService<TimeProvider>(), serializerOptions);
        });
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
        services.AddScoped<IIntegrationEventPublisher, OutboxIntegrationEventPublisher>();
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
