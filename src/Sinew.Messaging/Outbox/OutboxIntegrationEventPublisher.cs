using System.Threading;
using System.Threading.Tasks;
using Sinew.Infrastructure;

namespace Sinew.Messaging;

/// <summary>
/// Stages an integration event in the scope's current store transaction, or, when there is none, in a transaction of its own that
/// commits before the call returns. The second case is durable but not atomic with the caller's business writes, so it is
/// counted separately.
/// </summary>
internal sealed class OutboxIntegrationEventPublisher(
    IMessageStore store,
    MessageStager stager,
    StoreTransactionAccessor transactions,
    ICallerContextAccessor caller,
    MessagingTelemetry telemetry) : IIntegrationEventPublisher
{
    public async ValueTask PublishAsync(IIntegrationEvent evt, CancellationToken ct)
    {
        // Tenant routes the message. The user identity is not copied: the design leaves open whether it may travel in clear.
        var options = new StageOptions { Tenant = caller.Current.Tenant };

        if (transactions.Current is { } current)
        {
            await stager.StageAsync(current, evt, options, ct).ConfigureAwait(false);
            telemetry.Staged("transaction");
            return;
        }

        var own = await store.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (own.ConfigureAwait(false))
        {
            await stager.StageAsync(own, evt, options, ct).ConfigureAwait(false);

            // Once the commit starts the caller can no longer take the event back, so it ignores the caller token and the
            // result is never ambiguous.
            await own.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        telemetry.Staged("own-transaction");
    }
}
