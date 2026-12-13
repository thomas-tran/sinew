using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>Where in the consumer lifecycle a delivery failed.</summary>
public enum ConsumerStage
{
    /// <summary>The envelope, contract, handler lookup or dedupe check refused the message before any user code ran. Not retried: the input will not change.</summary>
    Validation,

    /// <summary>The handler threw, or the store failed while it ran or committed.</summary>
    Handler,

    /// <summary>The <see cref="MessageConsumerOptions.OnSucceeded"/> hook threw.</summary>
    OnSucceeded,
}

/// <summary>What the <see cref="MessageConsumerOptions.OnSucceeded"/> hook sees.</summary>
public sealed class ConsumerSucceededContext
{
    internal ConsumerSucceededContext(string consumer, EnvelopeHeader header, int deliveryCount, bool isDuplicate)
    {
        Consumer = consumer;
        Header = header;
        DeliveryCount = deliveryCount;
        IsDuplicate = isDuplicate;
        IdempotencyKey = consumer + ":" + header.Id;
    }

    /// <summary>The consumer name.</summary>
    public string Consumer { get; }

    /// <summary>The validated envelope of the message.</summary>
    public EnvelopeHeader Header { get; }

    /// <summary>How many times the broker delivered this message, starting at 1.</summary>
    public int DeliveryCount { get; }

    /// <summary>
    /// <see langword="true"/> when the inbox had already recorded the message, so the handler did not run on this delivery. An earlier
    /// delivery may have committed and then failed in the hook, so the hook runs again: it is at least once, and must tolerate a repeat.
    /// Always <see langword="false"/> for a consumer without a message store, which cannot tell.
    /// </summary>
    public bool IsDuplicate { get; }

    /// <summary>The business key of the message, or <see langword="null"/>.</summary>
    public BusinessKey? BusinessKey => Header.BusinessKey;

    /// <summary>A key that is the same on every delivery of this message to this consumer. Use it to make the hook's own effect idempotent.</summary>
    public string IdempotencyKey { get; }
}

/// <summary>What the <see cref="MessageConsumerOptions.OnFailed"/> hook sees: the failure and what the consumer is about to do about it.</summary>
public sealed class ConsumerFailedContext
{
    internal ConsumerFailedContext(string consumer, EnvelopeHeader? header, int deliveryCount, ConsumerStage stage, Exception? exception, SettlementDecision decision)
    {
        Consumer = consumer;
        Header = header;
        DeliveryCount = deliveryCount;
        Stage = stage;
        Exception = exception;
        Decision = decision;
    }

    /// <summary>The consumer name.</summary>
    public string Consumer { get; }

    /// <summary>The envelope, or <see langword="null"/> when it could not be read.</summary>
    public EnvelopeHeader? Header { get; }

    /// <summary>How many times the broker delivered this message, starting at 1.</summary>
    public int DeliveryCount { get; }

    /// <summary>Where the delivery failed.</summary>
    public ConsumerStage Stage { get; }

    /// <summary>The exception, or <see langword="null"/> for a refusal that had none (an unknown contract, a duplicate ID with another payload).</summary>
    public Exception? Exception { get; }

    /// <summary>
    /// What the consumer will tell the transport next: <see cref="SettlementKind.RetryLater"/> to abandon the message or
    /// <see cref="SettlementKind.Reject"/> to dead-letter it. The hook runs before the transport acts on it and cannot change it.
    /// </summary>
    public SettlementDecision Decision { get; }
}

/// <summary>What a failure policy is asked to decide about.</summary>
/// <param name="Consumer">The consumer name.</param>
/// <param name="Header">The validated envelope.</param>
/// <param name="DeliveryCount">How many times the broker delivered the message, starting at 1.</param>
/// <param name="Stage">Where the delivery failed: <see cref="ConsumerStage.Handler"/> or <see cref="ConsumerStage.OnSucceeded"/>.</param>
/// <param name="Exception">What was thrown.</param>
public readonly record struct FailureContext(string Consumer, EnvelopeHeader Header, int DeliveryCount, ConsumerStage Stage, Exception Exception);

/// <summary>What a failure policy can do with a failed delivery.</summary>
public enum FailureAction
{
    /// <summary>Give the message back to the broker, not before the delay.</summary>
    RetryLater,

    /// <summary>Refuse the message for good.</summary>
    Reject,
}

/// <summary>A failure policy's answer.</summary>
/// <param name="Action">What to do.</param>
/// <param name="Delay">The earliest redelivery for <see cref="FailureAction.RetryLater"/>, or <see langword="null"/> to let the broker decide.</param>
/// <param name="Reason">The reason code for <see cref="FailureAction.Reject"/>.</param>
/// <param name="Description">Free text for the broker's settlement record. No payload content, no secrets.</param>
public readonly record struct FailureDecision(FailureAction Action, TimeSpan? Delay = null, string? Reason = null, string? Description = null)
{
    /// <summary>Give the message back to the broker and let it decide when to redeliver and when to dead-letter. No delay, no attempt counting here.</summary>
    /// <returns>The decision.</returns>
    public static FailureDecision Abandon() => new(FailureAction.RetryLater);

    /// <summary>Give the message back to the broker, not before <paramref name="delay"/>.</summary>
    /// <param name="delay">The earliest redelivery, or <see langword="null"/>.</param>
    /// <param name="description">Free text for the broker's record, or <see langword="null"/>.</param>
    /// <returns>The decision.</returns>
    public static FailureDecision RetryLater(TimeSpan? delay, string? description = null) => new(FailureAction.RetryLater, delay, Description: description);

    /// <summary>Refuse the message for good.</summary>
    /// <param name="reason">A reason code, for example <see cref="RejectReason.RetriesExhausted"/> or one of your own.</param>
    /// <param name="description">Free text for the broker's record, or <see langword="null"/>.</param>
    /// <returns>The decision.</returns>
    public static FailureDecision Reject(string reason, string? description = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);
        return new FailureDecision(FailureAction.Reject, Reason: reason, Description: description);
    }
}

/// <summary>
/// Decides what happens to a delivery whose handler or <see cref="MessageConsumerOptions.OnSucceeded"/> hook threw. It does not see
/// refusals (an unknown contract, a <see cref="RejectMessageException"/>): those are final. Register one on
/// <see cref="MessageConsumerOptions.FailurePolicy"/>; the built-ins are in <see cref="FailurePolicies"/>.
/// </summary>
/// <remarks>
/// An exception thrown by the policy is not swallowed: it reaches the receiver, which does not settle the message, so the broker
/// redelivers it. The policy runs once per failed delivery and may be called concurrently, so it must not keep unguarded state.
/// </remarks>
public interface IFailurePolicy
{
    /// <summary>Decides what to do with a failed delivery.</summary>
    /// <param name="context">The failure.</param>
    /// <param name="ct">Cancelled when the receiver stops.</param>
    /// <returns>The decision.</returns>
    ValueTask<FailureDecision> DecideAsync(FailureContext context, CancellationToken ct);
}

/// <summary>The built-in failure policies.</summary>
public static class FailurePolicies
{
    /// <summary>
    /// Retries with a growing delay and rejects as <see cref="RejectReason.RetriesExhausted"/> when the delivery count reaches
    /// <paramref name="maxAttempts"/>. The delay starts at <paramref name="baseDelay"/> and doubles with each delivery up to
    /// <paramref name="maxDelay"/>. It counts the broker's delivery count, so it is only as exact as that count. An ordered subscription does not count the times it sent a message back unhandled. This is what a consumer
    /// does when no policy is set, with the settings of <see cref="MessageConsumerOptions"/>. Do not use it on a broker or platform that
    /// already retries, or every failure is retried twice over: use <see cref="BrokerManaged"/>.
    /// </summary>
    /// <param name="maxAttempts">The delivery count at which the message is rejected. At least 1.</param>
    /// <param name="baseDelay">The delay after the first failure. Not negative. Default one second.</param>
    /// <param name="maxDelay">The longest delay. Not below <paramref name="baseDelay"/>. Default 30 seconds.</param>
    /// <returns>The policy.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
    public static IFailurePolicy ExponentialRetry(int maxAttempts = 5, TimeSpan? baseDelay = null, TimeSpan? maxDelay = null)
    {
        var initial = baseDelay ?? TimeSpan.FromSeconds(1);
        var ceiling = maxDelay ?? TimeSpan.FromSeconds(30);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(initial, TimeSpan.Zero, nameof(baseDelay));
        ArgumentOutOfRangeException.ThrowIfLessThan(ceiling, initial, nameof(maxDelay));
        return new ExponentialRetryPolicy(maxAttempts, initial, ceiling);
    }

    /// <summary>
    /// Leaves retry and dead-lettering to the broker or platform that owns them (a Service Bus max delivery count, a Functions host
    /// retry policy). Every failure is settled once as <see cref="SettlementKind.RetryLater"/> with no delay, the failure hook is called once, and the
    /// consumer counts no attempts, so a message the broker keeps redelivering is never rejected by Sinew. The broker must have a limit
    /// of its own; without one a poison message is redelivered for ever.
    /// </summary>
    public static IFailurePolicy BrokerManaged { get; } = new BrokerManagedPolicy();

    /// <summary>Wraps your own decision function.</summary>
    /// <param name="decide">Called once per failed delivery.</param>
    /// <returns>The policy.</returns>
    public static IFailurePolicy Custom(Func<FailureContext, CancellationToken, ValueTask<FailureDecision>> decide)
    {
        ArgumentNullException.ThrowIfNull(decide);
        return new CustomPolicy(decide);
    }

    internal sealed class ExponentialRetryPolicy(int maxAttempts, TimeSpan baseDelay, TimeSpan maxDelay) : IFailurePolicy
    {
        public ValueTask<FailureDecision> DecideAsync(FailureContext context, CancellationToken ct)
        {
            if (context.DeliveryCount >= maxAttempts)
            {
                return new ValueTask<FailureDecision>(FailureDecision.Reject(
                    RejectReason.RetriesExhausted, $"The handler failed on {context.DeliveryCount} deliveries."));
            }

            // Clamped before shifting so a large delivery count cannot overflow the shift or the tick arithmetic.
            var exponent = Math.Clamp(context.DeliveryCount - 1, 0, 30);
            var ticks = Math.Min(baseDelay.Ticks * (double)(1L << exponent), maxDelay.Ticks);
            return new ValueTask<FailureDecision>(FailureDecision.RetryLater(TimeSpan.FromTicks((long)ticks)));
        }
    }

    private sealed class BrokerManagedPolicy : IFailurePolicy
    {
        public ValueTask<FailureDecision> DecideAsync(FailureContext context, CancellationToken ct) =>
            new(FailureDecision.Abandon());
    }

    private sealed class CustomPolicy(Func<FailureContext, CancellationToken, ValueTask<FailureDecision>> decide) : IFailurePolicy
    {
        public ValueTask<FailureDecision> DecideAsync(FailureContext context, CancellationToken ct) => decide(context, ct);
    }
}
