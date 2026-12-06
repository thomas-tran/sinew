using System.Threading;
using System.Threading.Tasks;
using Sinew.Infrastructure;

namespace Sinew.Messaging;

/// <summary>
/// Stages an integration event in the scope's current store transaction, or, when there is none, in a transaction of its own that
/// commits before the call returns. The second case is durable but not atomic with the caller's business writes, so it is
/// counted separately. Events of a destination marked with <c>PublishDirect</c> bypass the outbox and are sent before the call returns.
/// </summary>
internal sealed class OutboxIntegrationEventPublisher(
    ScopeTransactions scope,
    MessageStager stager,
    ICallerContextAccessor caller,
    MessagingTelemetry telemetry,
    DirectRoutes directRoutes,
    IDirectPublisher direct) : IIntegrationEventPublisher
{
    public async ValueTask PublishAsync(IIntegrationEvent evt, CancellationToken ct)
    {
        if (directRoutes.Includes(evt.GetType()))
        {
            await direct.PublishAsync(evt, ct: ct).ConfigureAwait(false);
            return;
        }

        // Tenant routes the message. The user identity is not copied: the design leaves open whether it may travel in clear.
        var options = new StageOptions { Tenant = caller.Current.Tenant };
        var staging = await scope.RunAsync(
            async transaction => await stager.StageAsync(transaction, evt, options, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        telemetry.Staged(staging);
    }
}
