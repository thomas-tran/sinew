using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sinew.Infrastructure;

namespace Sinew.Messaging;

/// <summary>Registers Sinew messaging with dependency injection.</summary>
public static class MessagingServiceCollectionExtensions
{
    /// <summary>
    /// Makes <c>PublishAsync</c> stage integration events in the outbox and registers what moves them: the contract allowlist,
    /// serializer, stager and relay. Call it once, after <c>AddSinew()</c>. Nothing runs until the builder's
    /// <c>UseHost()</c> is called: then hosted services run the relay, the receivers of <c>Subscribe(...)</c> and maintenance.
    /// Without <c>UseHost()</c> the application runs <see cref="OutboxRelay.RunAsync"/> itself.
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

        var hostOptions = builder.BuildHostOptions();
        var subscriptions = builder.Subscriptions;
        var retention = builder.BuildRetentionOptions();
        if (retention is not null && hostOptions is null)
        {
            throw new InvalidOperationException("UseRetention() needs UseHost(): the retention loop runs as a hosted service.");
        }

        if (hostOptions is null && subscriptions.Count > 0)
        {
            throw new InvalidOperationException("Subscribe(...) needs UseHost(): only the consumer host starts receivers.");
        }

        var contracts = builder.BuildContracts();
        foreach (var subscription in subscriptions)
        {
            if (!contracts.Entries.Any(e => string.Equals(e.Destination, subscription.Destination, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    $"Subscription '{subscription.Consumer}' reads destination '{subscription.Destination}', but no registered contract uses it. Register the contract first.");
            }
        }

        foreach (var subscription in subscriptions)
        {
            if (subscription.Batch is { } batch
                && !contracts.Entries.Any(e => e.ClrType == batch.ContractType && string.Equals(e.Destination, subscription.Destination, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    $"Subscription '{subscription.Consumer}' collects batches of {batch.ContractType.Name} from destination '{subscription.Destination}', but that type is not registered as a contract for that destination. Register it with AddContract first.");
            }
        }

        if (contracts.FirstEncryptedContract is { } encrypted)
        {
            RequireRegistered<IMessageKeyProvider>(services, $"a key provider because contract '{encrypted}' is encrypted (encrypt: true, or [Encrypted] on its type): call UseKeyProvider(...). Without one it could not be sent or read");
        }

        var wireProfiles = builder.BuildWireProfiles(contracts.Entries.Select(e => e.Destination));
        var directDestinations = builder.BuildDirectDestinations(contracts.Entries.Select(e => e.Destination));
        var relayOptions = builder.BuildRelayOptions();
        relayOptions.WireProfiles = wireProfiles;
        relayOptions.OrderedDestinations = builder.BuildOrderedDestinations(contracts.Entries.Select(e => e.Destination));
        var claimCheckOptions = builder.BuildClaimCheckOptions(contracts.Entries.Select(e => e.Destination));
        var maxPayloadBytes = builder.MaxPayloadBytes;
        var serviceName = builder.ServiceName;
        var propagateBaggage = builder.BuildPropagateBaggage();
        services.AddSingleton(new TraceBaggageOption(propagateBaggage));

        var stagerOptions = new MessageStagerOptions { Shards = builder.Shards, WireProfiles = wireProfiles };
        var recurringDefinitions = builder.BuildRecurring();
        var recurringOptions = builder.BuildRecurringOptions();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(contracts);
        services.AddSingleton(wireProfiles);
        services.AddSingleton(sp =>
        {
            var serializerOptions = new MessageSerializerOptions { KeyProvider = sp.GetService<IMessageKeyProvider>(), PropagateBaggage = propagateBaggage, MaxPayloadBytes = maxPayloadBytes };
            if (serviceName is not null)
            {
                serializerOptions.ServiceName = serviceName;
            }

            return new MessageSerializer(sp.GetRequiredService<ContractRegistry>(), sp.GetRequiredService<TimeProvider>(), serializerOptions);
        });
        services.AddSingleton(sp => new MessageStager(sp.GetRequiredService<MessageSerializer>(), stagerOptions));
        services.AddSingleton(sp => new MessagingTelemetry(sp.GetService<IMeterFactory>()));
        if (claimCheckOptions is not null)
        {
            services.AddSingleton(sp => new ClaimCheck(sp.GetRequiredService<IClaimCheckStore>(), claimCheckOptions, maxPayloadBytes, sp.GetRequiredService<MessagingTelemetry>()));
        }

        services.AddSingleton(sp => new DirectSender(
            sp.GetRequiredService<MessageSerializer>(),
            builder.RequireOrdering(sp.GetRequiredService<ITransport>()),
            wireProfiles,
            builder.Shards,
            relayOptions.OrderedDestinations,
            sp.GetRequiredService<MessagingTelemetry>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger<DirectSender>(),
            sp.GetService<ClaimCheck>()));
        services.AddSingleton(sp => new DirectRoutes(sp.GetRequiredService<ContractRegistry>(), directDestinations));
        services.AddSingleton(sp =>
        {
            relayOptions.ClaimCheck = sp.GetService<ClaimCheck>();
            return new OutboxRelay(
                sp.GetRequiredService<IMessageStore>(),
                builder.RequireOrdering(sp.GetRequiredService<ITransport>()),
                sp.GetRequiredService<TimeProvider>(),
                relayOptions,
                sp.GetService<IMeterFactory>(),
                sp.GetService<ILogger<OutboxRelay>>());
        });
        services.AddSingleton(sp => SubscriptionConsumers.CreateQuarantineService(sp, subscriptions));
        services.AddSingleton(sp => new SubscriptionSinks(sp, subscriptions));
        services.AddSingleton(sp => MessagingTopology.Create(contracts, subscriptions, directDestinations, stagerOptions.Shards, sp.GetRequiredService<ITransport>()));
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
        services.AddScoped<IDirectPublisher, DirectPublisher>();
        services.AddScoped<IMessageScheduler, OutboxMessageScheduler>();
        if (hostOptions is not null)
        {
            AddHost(services, hostOptions, relayOptions, subscriptions, retention, recurringDefinitions.Count > 0);
        }

        return services;
    }

    // Registration order is start order and the reverse is stop order: maintenance, relay, recurring schedules, then receivers. On stop
    // the receivers drain first and the schedules end next, so what they staged is still sent by the relay's final cycle.
    private static void AddHost(IServiceCollection services, MessagingHostOptions options, RelayOptions relayOptions, IReadOnlyList<SubscriptionRegistration> subscriptions, RetentionOptions? retention, bool hasRecurring)
    {
        services.AddSingleton(options);
        services.AddSingleton(sp => new ReceiverMonitor(sp.GetRequiredService<MessagingTelemetry>()));
        services.AddSingleton<IHostedService>(sp => new ClockSkewProbe(
            sp.GetRequiredService<IMessageStore>(),
            options,
            relayOptions,
            sp.GetRequiredService<MessagingTelemetry>(),
            sp.GetRequiredService<TimeProvider>(),
            options.RunRelay ? sp.GetRequiredService<OutboxRelay>() : null,
            sp.GetService<ILogger<ClockSkewProbe>>()));
        if (options.RunMaintenance)
        {
            services.AddSingleton<IHostedService, MaintenanceHostedService>();
            if (retention is not null)
            {
                services.AddSingleton(retention);
                services.AddSingleton<IHostedService, RetentionHostedService>();
            }
        }

        if (options.RunRelay)
        {
            services.AddSingleton<IHostedService, RelayHostedService>();
            services.AddSingleton<IHostedService, OutboxBacklogSampler>();
        }

        if (options.RunRecurring && hasRecurring)
        {
            services.AddSingleton<IHostedService, RecurringHostedService>();
        }

        if (options.RunReceivers && subscriptions.Count > 0)
        {
            services.AddSingleton<IHostedService>(sp => new ReceiverHostedService(
                sp, sp.GetRequiredService<ITransport>(), subscriptions, options));
        }
    }

    private static void RequireRegistered<T>(IServiceCollection services, string what)
    {
        if (!services.Any(d => d.ServiceType == typeof(T)))
        {
            throw new InvalidOperationException($"Messaging needs {what}.");
        }
    }
}
