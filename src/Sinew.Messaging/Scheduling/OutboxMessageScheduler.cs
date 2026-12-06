using System;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Infrastructure;

namespace Sinew.Messaging;

internal sealed class OutboxMessageScheduler(
    ScopeTransactions scope,
    MessageStager stager,
    ICallerContextAccessor caller,
    TimeProvider time,
    MessagingTelemetry telemetry) : IMessageScheduler
{
    public ValueTask<ScheduledMessageId> ScheduleAsync<T>(T message, TimeSpan delay, CancellationToken ct = default)
        where T : notnull
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        return ScheduleAsync(message, time.GetUtcNow() + delay, ct);
    }

    public async ValueTask<ScheduledMessageId> ScheduleAsync<T>(T message, DateTimeOffset at, CancellationToken ct = default)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(message);
        ct.ThrowIfCancellationRequested();

        // Tenant routes the message and scopes the cancel; the user identity is not copied, as for PublishAsync.
        var options = new StageOptions { Tenant = caller.Current.Tenant, DeliverAt = at };
        var id = Guid.Empty;
        var staging = await scope.RunAsync(
            async transaction => id = await stager.StageAsync(transaction, message, options, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        telemetry.Scheduled(staging);
        return new ScheduledMessageId(id.ToString("D"));
    }

    public async ValueTask<bool> CancelScheduledAsync(ScheduledMessageId id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var tenant = caller.Current.Tenant;
        var cancelled = false;

        // The store still keys rows by GUID. Text that is not a GUID cannot name a staged row, so it is simply unknown.
        if (Guid.TryParse(id.Value, out var messageId))
        {
            await scope.RunAsync(
                async transaction => cancelled = await transaction.CancelStagedAsync(messageId, tenant, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }

        telemetry.ScheduleCancelled(cancelled ? "cancelled" : "not-cancellable");
        return cancelled;
    }
}
