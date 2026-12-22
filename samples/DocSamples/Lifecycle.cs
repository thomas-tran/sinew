using System;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging;

namespace DocSamples.Lifecycle;

/// <summary>A downstream system a hook calls. The guide uses it for the examples; it is not part of Sinew.</summary>
public interface IAuditTrail
{
    ValueTask RecordHandledAsync(string idempotencyKey, CancellationToken ct);

    ValueTask RecordRefusedAsync(string messageId, string reason, CancellationToken ct);
}

public static class LifecycleSetup
{
    // #region subscribe-with-hooks
    public static void SubscribeWithHooks(SinewMessagingBuilder messaging, IAuditTrail audit)
    {
        messaging.Subscribe("shipping", "shipping-consumer", subscription =>
        {
            // Runs after the handlers committed and before the message is completed. If it throws, the message is not
            // completed: the failure policy decides what happens. It can run twice for one message, so key its effect.
            subscription.OnSucceeded = (context, ct) => audit.RecordHandledAsync(context.IdempotencyKey, ct);

            // Runs before the message is abandoned or dead-lettered. It cannot change the decision.
            subscription.OnFailed = (context, ct) => context.Decision.Kind == SettlementKind.Reject
                ? audit.RecordRefusedAsync(context.Header?.Id ?? "unreadable", context.Decision.Reason ?? "Rejected", ct)
                : default;

            // The consumer asks the broker to extend its lock this often while a hook runs. Keep it well below the lock duration.
            subscription.HookLeaseRenewInterval = TimeSpan.FromSeconds(10);
        });
    }
    // #endregion subscribe-with-hooks

    // #region exponential-retry
    public static void RetryEightTimes(SinewMessagingBuilder messaging)
    {
        // The default policy, with explicit numbers: delays of 2 s, 4 s, 8 s, up to 60 s, then reject as RetriesExhausted.
        messaging.Subscribe("shipping", "shipping-consumer", subscription =>
            subscription.FailurePolicy = FailurePolicies.ExponentialRetry(
                maxAttempts: 8,
                baseDelay: TimeSpan.FromSeconds(2),
                maxDelay: TimeSpan.FromMinutes(1)));
    }
    // #endregion exponential-retry

    // #region broker-managed
    public static void LetTheBrokerRetry(SinewMessagingBuilder messaging)
    {
        // Every failure goes back to the broker with no delay. The broker's own maximum delivery count dead-letters the message.
        // Sinew counts no attempts, so a broker with no limit redelivers a poison message for ever.
        messaging.Subscribe("shipping", "shipping-consumer", subscription =>
            subscription.FailurePolicy = FailurePolicies.BrokerManaged);
    }
    // #endregion broker-managed

    // #region custom-policy
    public static IFailurePolicy RetryOnlyWhatMayRecover() =>
        FailurePolicies.Custom((failure, _) => new ValueTask<FailureDecision>(failure.Exception switch
        {
            // A bad request will fail the same way next time.
            ArgumentException => FailureDecision.Reject("invalid-input", "The handler refused the input."),

            // A timeout may pass. Give up after three deliveries and keep the message for an operator.
            TimeoutException when failure.DeliveryCount >= 3 => FailureDecision.Reject(RejectReason.RetriesExhausted, "The downstream call kept timing out."),
            TimeoutException => FailureDecision.RetryLater(TimeSpan.FromSeconds(30 * failure.DeliveryCount)),

            // Anything else: let the broker decide.
            _ => FailureDecision.Abandon(),
        }));
    // #endregion custom-policy

    // #region storeless
    public static void SubscribeWithoutAStore(SinewMessagingBuilder messaging)
    {
        // For a consumer with no database of its own. No transaction opens and no inbox record is written, so a message the
        // broker delivers twice runs the handler twice: the handler must be safe to repeat. ConsumeContext.IdempotencyKey is
        // the same on every delivery of one message, for use as an upsert key. Staging a message from this handler fails.
        messaging.Subscribe("shipping", "carrier-notifier", subscription =>
            subscription.UseMessageStore = false);
    }
    // #endregion storeless

    // #region circuit-breaker
    public static void PauseDuringAnOutage(SinewMessagingBuilder messaging)
    {
        messaging.Subscribe("shipping", "shipping-consumer", subscription =>
            subscription.CircuitBreaker = new CircuitBreakerOptions
            {
                FailureRatio = 0.5,
                MinimumDeliveries = 20,
                SamplingDuration = TimeSpan.FromMinutes(1),
                BreakDuration = TimeSpan.FromSeconds(30),
            });
    }
    // #endregion circuit-breaker

    // #region quarantine-outbox-rows
    public static void QuarantineDamagedOutboxRows(SinewMessagingBuilder messaging)
    {
        // The relay moves an outbox row whose stored envelope is damaged to the quarantine and goes on with the shard.
        // Later messages of that row's ordering key are then sent without it.
        messaging.ConfigureRelay(relay => relay.UnreadableRows = UnreadableRowPolicy.Quarantine);
    }
    // #endregion quarantine-outbox-rows

    // #region quarantine-subscription
    public static void QuarantinePoisonMessages(SinewMessagingBuilder messaging)
    {
        // Every message this consumer rejects is written to the store before the broker settles it. Needs a store that supports
        // quarantine (in-memory, PostgreSQL), checked when the host starts.
        messaging.Subscribe("shipping", "shipping-consumer", subscription =>
            subscription.QuarantineRejected = true);
    }
    // #endregion quarantine-subscription
}

// #region operate-quarantine
/// <summary>Resolve what the shipping consumer parked, after the bug that parked it was fixed.</summary>
public sealed class QuarantineOperations(QuarantineService quarantine)
{
    public async Task<int> ReplayBadCarriersAsync(string actor, CancellationToken ct)
    {
        var replayed = 0;
        var parked = await quarantine.ListAsync(new QuarantineQuery { Consumer = "shipping-consumer", Reason = "bad-carrier" }, ct);
        foreach (var record in parked)
        {
            // Runs the stored message through the consumer that rejected it. Only a handled message resolves the record, and it records the actor.
            if (await quarantine.ReplayAsync(record.Entry.QuarantineId, actor, ct) == ReplayOutcome.Handled)
            {
                replayed++;
            }
        }

        return replayed;
    }

    public ValueTask<bool> GiveUpAsync(string quarantineId, string actor, string reason, CancellationToken ct) => quarantine.DiscardAsync(quarantineId, actor, reason, ct);
}
// #endregion operate-quarantine
