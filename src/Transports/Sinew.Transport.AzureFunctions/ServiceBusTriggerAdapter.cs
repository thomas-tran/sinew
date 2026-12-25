using System;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sinew.Messaging;
using Sinew.Transport.AzureServiceBus;

namespace Sinew.Transport.AzureFunctions;

/// <summary>
/// Runs the Sinew consumer pipeline once for the message a Service Bus trigger delivers, and settles the message through the
/// <see cref="ServiceBusMessageActions"/> the trigger provides. The Functions host owns the receiver, the lock renewal while the
/// function runs and the scaling; this adapter creates no receiver and renews nothing by itself.
/// </summary>
/// <remarks>
/// The trigger must have auto-complete off (<c>AutoCompleteMessages = false</c> on the attribute, or <c>autoCompleteMessages</c> in
/// host.json). With it on, the host completes the message after the function returns, on top of the settlement made here, and fails.
/// The adapter cannot see that setting. Limits: a retry delay cannot be honoured, because Service Bus abandon redelivers at once
/// (see <see cref="SettlementKind.RetryLater"/> below); session-enabled triggers pass <c>ServiceBusSessionMessageActions</c>, which this
/// adapter does not accept; Native AOT is not claimed.
/// </remarks>
public sealed class ServiceBusTriggerAdapter
{
    // The trigger has no entity name of its own; this is what the metric and the log show.
    private const string Entity = "azure-functions-trigger";

    private readonly SubscriptionSinks? _sinks;
    private readonly ILogger _logger;
    private readonly ServiceBusTelemetry _telemetry;

    /// <summary>Creates the adapter. Internal: the registration method is the supported path, and a public constructor would freeze Azure SDK message types in a 1.0 signature.</summary>
    /// <param name="sinks">The sinks of the app's <c>Subscribe(...)</c> subscriptions, or <see langword="null"/> when only the overload that takes a sink is used.</param>
    /// <param name="meterFactory">Creates the meter, or <see langword="null"/> for a private one.</param>
    /// <param name="logger">Receives warnings, or <see langword="null"/> for none.</param>
    internal ServiceBusTriggerAdapter(SubscriptionSinks? sinks, IMeterFactory? meterFactory = null, ILogger<ServiceBusTriggerAdapter>? logger = null)
    {
        _sinks = sinks;
        _logger = logger ?? NullLogger<ServiceBusTriggerAdapter>.Instance;
        _telemetry = new ServiceBusTelemetry(meterFactory);
    }

    /// <summary>Runs the consumer of a subscription declared with <c>Subscribe(destination, consumer)</c> for one message.</summary>
    /// <param name="consumer">The consumer name of the subscription.</param>
    /// <param name="message">The message the trigger delivered.</param>
    /// <param name="actions">The settlement object the trigger delivered with it.</param>
    /// <param name="ct">The function's cancellation token. Cancelling it leaves the message unsettled, so its lock runs out and it returns.</param>
    /// <returns>A task that completes when the message is settled.</returns>
    /// <exception cref="ArgumentException">No subscription has this consumer name.</exception>
    /// <exception cref="InvalidOperationException">The adapter has no subscriptions: Sinew messaging was not added, or the overload that takes a sink should be used.</exception>
    public ValueTask HandleAsync(string consumer, ServiceBusReceivedMessage message, ServiceBusMessageActions actions, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        var sinks = _sinks ?? throw new InvalidOperationException(
            "The adapter was created without subscriptions. Register it with AddSinewServiceBusTrigger() after AddSinewMessaging(...), or call the overload that takes an IMessageSink.");
        return HandleAsync(sinks.For(consumer), message, actions, ct);
    }

    /// <summary>Runs a sink for one message.</summary>
    /// <param name="sink">The sink, normally a <see cref="MessageConsumer"/>.</param>
    /// <param name="message">The message the trigger delivered.</param>
    /// <param name="actions">The settlement object the trigger delivered with it.</param>
    /// <param name="ct">The function's cancellation token. Cancelling it leaves the message unsettled, so its lock runs out and it returns.</param>
    /// <returns>A task that completes when the message is settled.</returns>
    /// <exception cref="InvalidOperationException">The sink asked to settle later (<see cref="SettlementKind.Deferred"/>), which a trigger invocation cannot do.</exception>
    public async ValueTask HandleAsync(IMessageSink sink, ServiceBusReceivedMessage message, ServiceBusMessageActions actions, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(actions);

        var delivery = new Delivery(this, message, actions);
        // A sink that throws leaves the message unsettled and the exception reaches the host, which abandons the message itself.
        var decision = ServiceBusMessageMapping.RefusalOf(message)
            ?? await sink.OnMessageAsync(ServiceBusMessageMapping.ToEnvelope(message, delivery), ct).ConfigureAwait(false);
        if (decision.Kind == SettlementKind.Deferred)
        {
            throw new InvalidOperationException(
                "The consumer asked to settle the message later (Deferred), but a Service Bus trigger invocation ends when this call returns, so nobody could settle it. Return Complete, RetryLater or Reject.");
        }

        if (!delivery.Settled)
        {
            await delivery.SettleAsync(decision, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The handle the consumer sees as <see cref="IncomingEnvelope.Received"/>: settles through the actions, at most once.</summary>
    private sealed class Delivery(ServiceBusTriggerAdapter owner, ServiceBusReceivedMessage message, ServiceBusMessageActions actions) : IReceivedMessage
    {
        private int _settled;

        public bool Settled => Volatile.Read(ref _settled) == 1;

        public ValueTask CompleteAsync(CancellationToken ct) => SettleAsync(SettlementDecision.Complete, ct);

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => SettleAsync(SettlementDecision.RetryLater(delay), ct);

        public ValueTask RejectAsync(string reason, CancellationToken ct) => SettleAsync(SettlementDecision.Reject(reason), ct);

        public async ValueTask RenewLeaseAsync(CancellationToken ct)
        {
            try
            {
                await actions.RenewMessageLockAsync(message, ct).ConfigureAwait(false);
            }
            catch (ServiceBusException ex) when (ServiceBusMessageMapping.IsLockLost(ex))
            {
                owner.LockLost(message);
            }
        }

        public async ValueTask SettleAsync(SettlementDecision decision, CancellationToken ct)
        {
            if (decision.Kind == SettlementKind.Deferred)
            {
                throw new ArgumentException("A Deferred decision does not settle the message; give Complete, RetryLater or Reject.", nameof(decision));
            }

            if (Interlocked.Exchange(ref _settled, 1) == 1)
            {
                throw new InvalidOperationException($"Message {ServiceBusMessageMapping.LogId(message)} was already settled.");
            }

            try
            {
                switch (decision.Kind)
                {
                    case SettlementKind.Complete:
                        await actions.CompleteMessageAsync(message, ct).ConfigureAwait(false);
                        break;
                    case SettlementKind.Reject:
                        var reason = decision.Reason ?? "Rejected";
                        ServiceBusLog.DeadLettered(owner._logger, Entity, ServiceBusMessageMapping.LogId(message), reason);
                        await actions.DeadLetterMessageAsync(message, ServiceBusMessageMapping.DeadLetterProperties(decision), reason, decision.Description, ct).ConfigureAwait(false);
                        break;
                    default:
                        // The delay is dropped on purpose: the service redelivers an abandoned message at once and the trigger has no
                        // way to schedule a copy. The service's own max delivery count dead-letters a message that keeps failing.
                        await actions.AbandonMessageAsync(message, null, ct).ConfigureAwait(false);
                        break;
                }
            }
            catch (ServiceBusException ex) when (ServiceBusMessageMapping.IsLockLost(ex))
            {
                // Another receiver has the message or it was redelivered; nothing the function can do, so it is counted, not failed.
                owner.LockLost(message);
            }
        }
    }

    private void LockLost(ServiceBusReceivedMessage message)
    {
        ServiceBusLog.LockLost(_logger, Entity, ServiceBusMessageMapping.LogId(message), "the service no longer knows the lock");
        _telemetry.LockLost(Entity);
    }
}
