using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sinew.Infrastructure;

namespace Sinew.Messaging;

/// <summary>
/// Hands a received message to the <c>IEventHandler</c>s of this service through the generated event routes. Each delivery gets its own
/// DI scope with a workload caller, and the consumer's store transaction is current in that scope, so a handler that publishes
/// stages the follow-up in the transaction that also holds the inbox record. All knowledge of how a delivery maps to a scope lives
/// here, so the lifecycle (hooks, a mode without a store transaction) can change without touching the public surface.
/// </summary>
internal sealed class EventDelivery(IServiceScopeFactory scopes, string consumer, ILogger? logger = null)
{
    public async ValueTask HandleAsync(object message, ConsumeContext context, CancellationToken ct)
    {
        // Opened here, around the handlers, because this is where application code starts; the scope ends with the delivery.
        using var logScope = MessagingLogScope.Begin(logger, context.Header, consumer);
        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var services = scope.ServiceProvider;

            // The workload identity is the consumer, never the originating user: the envelope user is for audit and not an access input.
            services.GetRequiredService<ICallerContextAccessor>().Set(
                CallerContext.Create(CallerKind.Workload, "consumer", serviceId: "consumer:" + consumer, tenant: context.Header.Tenant));
            var accessor = services.GetRequiredService<StoreTransactionAccessor>();

            // A store-less consumer has no transaction to make current. Marking the scope makes a handler that publishes, schedules or
            // runs idempotent work fail with a clear error, where ScopeTransactions would otherwise open a transaction of its own and
            // quietly give the consumer the store it was configured not to have.
            using var binding = context.HasTransaction
                ? accessor.Use(context.Transaction)
                : accessor.UseNoStore($"Consumer '{consumer}' is store-less (UseMessageStore is false), so a handler cannot publish, schedule or run idempotent work: each needs a store transaction. Set UseMessageStore to true for this subscription.");
            await services.GetRequiredService<ILocalEventDelivery>().DeliverAsync((IEvent)message, ct).ConfigureAwait(false);
        }
    }
}
