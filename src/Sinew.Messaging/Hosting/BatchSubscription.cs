using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Infrastructure;

namespace Sinew.Messaging;

/// <summary>What the builder keeps about a batch subscription until the host creates its consumer. The contract type is only known as a type argument, so it travels in the subclass.</summary>
internal abstract class BatchSubscription(BatchOptions options, Type contractType)
{
    public BatchOptions Options { get; } = options;

    public Type ContractType { get; } = contractType;

    /// <summary>Registers the batch handler of the contract on the consumer. Fails at host start when no <c>IBatchHandler&lt;T&gt;</c> is registered.</summary>
    public abstract void Attach(MessageConsumer consumer, IServiceProvider services, string consumerName);
}

internal sealed class BatchSubscription<T>(BatchOptions options) : BatchSubscription(options, typeof(T))
    where T : notnull
{
    public override void Attach(MessageConsumer consumer, IServiceProvider services, string consumerName)
    {
        // Found at startup, not at the first batch: by then messages are already held under a lease that a missing handler would waste.
        using (var scope = services.CreateScope())
        {
            if (scope.ServiceProvider.GetService<IBatchHandler<T>>() is null)
            {
                throw new InvalidOperationException(
                    $"Subscription '{consumerName}' collects batches of {typeof(T).Name}, but no IBatchHandler<{typeof(T).Name}> is registered. Register one, for example services.AddScoped<IBatchHandler<{typeof(T).Name}>, YourBatchHandler>().");
            }
        }

        var delivery = new BatchDelivery<T>(services.GetRequiredService<IServiceScopeFactory>(), consumerName);
        consumer.HandleBatch<T>(delivery.HandleAsync);
    }
}

/// <summary>
/// Hands a batch to its <see cref="IBatchHandler{T}"/> in a DI scope with a workload caller and the batch transaction current, the
/// way <see cref="EventDelivery"/> does for one message, and after the same access check on the contract's <see cref="AccessAttribute"/>.
/// </summary>
internal sealed class BatchDelivery<T>(IServiceScopeFactory scopes, string consumer)
    where T : notnull
{
    // Read from the type once, because a contract with only a batch handler has no generated route to take it from.
    private static readonly RouteDescriptor? Access = DescribeAccess();

    public async ValueTask HandleAsync(MessageBatch<T> batch, CancellationToken ct)
    {
        // The caller identity carries one tenant, so a batch with two would run some of its messages as the wrong tenant. The batching
        // sink never builds one; a caller of OnBatchAsync that does gets a failure, which the consumer isolates message by message.
        var tenant = batch[0].Context.Header.Tenant;
        foreach (var item in batch)
        {
            if (!string.Equals(item.Context.Header.Tenant, tenant, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"A batch for consumer '{consumer}' holds messages of more than one tenant, but a handler runs as one tenant. Batch each tenant's messages separately.");
            }
        }

        var scope = DeliveryScope.For(batch.HasTransaction ? batch.Transaction : null, scopes);
        await using (scope.ConfigureAwait(false))
        {
            var services = scope.Services;
            services.GetRequiredService<ICallerContextAccessor>().Set(
                CallerContext.Create(CallerKind.Workload, "consumer", serviceId: "consumer:" + consumer, tenant: tenant));
            if (Access is not null)
            {
                await services.GetRequiredService<ILocalEventDelivery>().RequireAccessAsync(Access, ct).ConfigureAwait(false);
            }

            var accessor = services.GetRequiredService<StoreTransactionAccessor>();
            using var binding = batch.HasTransaction
                ? accessor.Use(batch.Transaction)
                : accessor.UseNoStore(consumer);
            await services.GetRequiredService<IBatchHandler<T>>().HandleAsync(batch, ct).ConfigureAwait(false);
        }
    }

    private static RouteDescriptor? DescribeAccess() =>
        typeof(T).GetCustomAttribute<AccessAttribute>(inherit: false) is { } access
            ? new RouteDescriptor(typeof(T).FullName ?? typeof(T).Name, RouteKind.Event, AccessLevel.Protected, access.Policy, access.Callers)
            : null;
}
