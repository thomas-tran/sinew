using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Infrastructure;

namespace Sinew.Messaging;

/// <summary>Adds the sagas of one subscription. Passed to <see cref="SinewMessagingBuilder.SubscribeSagas"/>.</summary>
public sealed class SagaSubscriptionBuilder
{
    private readonly List<Action<IServiceProvider, SagaHost>> _sagas = [];
    private readonly SagaOptions _options = new();

    internal SagaSubscriptionBuilder()
    {
    }

    /// <summary>Adds a saga. Names are unique in a subscription.</summary>
    /// <typeparam name="TSaga">The saga class.</typeparam>
    /// <typeparam name="TState">The state type.</typeparam>
    /// <param name="definition">The definition.</param>
    /// <returns>This builder.</returns>
    public SagaSubscriptionBuilder Add<TSaga, TState>(SagaDefinition<TSaga, TState> definition)
        where TSaga : Saga<TState>
        where TState : SagaState, new()
    {
        ArgumentNullException.ThrowIfNull(definition);
        _sagas.Add((_, host) => host.Add(definition));
        return this;
    }

    /// <summary>Adds a saga whose definition needs services, such as settings. The callback runs when the consumer is built, with the root provider.</summary>
    /// <typeparam name="TSaga">The saga class.</typeparam>
    /// <typeparam name="TState">The state type.</typeparam>
    /// <param name="definition">Builds the definition.</param>
    /// <returns>This builder.</returns>
    public SagaSubscriptionBuilder Add<TSaga, TState>(Func<IServiceProvider, SagaDefinition<TSaga, TState>> definition)
        where TSaga : Saga<TState>
        where TState : SagaState, new()
    {
        ArgumentNullException.ThrowIfNull(definition);
        _sagas.Add((services, host) => host.Add(definition(services)));
        return this;
    }

    /// <summary>Changes the settings the sagas of this subscription share. Calls accumulate and run in order.</summary>
    /// <param name="configure">Changes the options.</param>
    /// <returns>This builder.</returns>
    public SagaSubscriptionBuilder Configure(Action<SagaOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_options);
        return this;
    }

    internal SagaSubscription Build(string consumer)
    {
        if (_sagas.Count == 0)
        {
            throw new InvalidOperationException($"Saga subscription '{consumer}' has no saga, so it would reject every message. Add one with sagas.Add(definition).");
        }

        _options.Validate();
        return new SagaSubscription([.. _sagas], _options);
    }
}

/// <summary>What the builder keeps about a saga subscription until the host creates its consumer.</summary>
internal sealed class SagaSubscription(IReadOnlyList<Action<IServiceProvider, SagaHost>> sagas, SagaOptions options)
{
    /// <summary>Registers the sagas on the consumer. Fails at host start when a saga cannot work as configured.</summary>
    public void Attach(MessageConsumer consumer, IServiceProvider services, SubscriptionRegistration subscription)
    {
        var host = new SagaHost(services.GetRequiredService<TimeProvider>(), options, services.GetService<IMeterFactory>())
        {
            AccessGuard = new SagaAccess(services.GetRequiredService<IServiceScopeFactory>(), subscription.Consumer).RequireAsync,
        };
        foreach (var add in sagas)
        {
            add(services, host);
        }

        host.Register(consumer);
        if (host.HasTimeouts)
        {
            RequireTimeoutsArrive(services.GetRequiredService<ContractRegistry>(), subscription);
        }
    }

    private static void RequireTimeoutsArrive(ContractRegistry contracts, SubscriptionRegistration subscription)
    {
        var destination = contracts.Entries.First(e => e.ClrType == typeof(SagaTimeout)).Destination;
        if (!string.Equals(destination, subscription.Destination, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Saga subscription '{subscription.Consumer}' reads destination '{subscription.Destination}', but saga timeouts are sent to '{destination}', so a timeout would never reach its saga. Pass '{subscription.Destination}' to AddSagaTimeouts. A service has one timeout destination: put every saga with a timeout on it.");
        }
    }
}

/// <summary>Asks the gate whether the consumer may hand a message to a saga, for the message types that declare <c>[Access]</c>.</summary>
internal sealed class SagaAccess(IServiceScopeFactory scopes, string consumer)
{
    private readonly ConcurrentDictionary<Type, RouteDescriptor?> _access = new();

    public async ValueTask RequireAsync(Type message, ConsumeContext context, CancellationToken ct)
    {
        if (_access.GetOrAdd(message, ContractAccess.Of) is not { } access)
        {
            return;
        }

        var scope = DeliveryScope.For(context.HasTransaction ? context.Transaction : null, scopes);
        await using (scope.ConfigureAwait(false))
        {
            ContractAccess.SetCaller(scope.Services, consumer, context.Header.Tenant);
            await ContractAccess.RequireAsync(scope.Services, access, ct).ConfigureAwait(false);
        }
    }
}
