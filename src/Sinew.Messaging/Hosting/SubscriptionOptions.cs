using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>Settings of one subscription. Passed to <see cref="SinewMessagingBuilder.Subscribe"/>.</summary>
public sealed class SubscriptionOptions
{
    /// <summary>The most messages of this subscription handled at once. Default 1, which also keeps per-key order within the subscription.</summary>
    public int MaxInFlight { get; set; } = 1;

    /// <summary>
    /// Handles the messages of one ordering key one at a time, in delivery order, and different keys in parallel up to
    /// <see cref="MaxInFlight"/>. A message that fails and is to be retried keeps its key: the retry runs in this process after the
    /// failure policy's delay, and the next message of the key waits, so no later message overtakes it. The host fails at start when the
    /// transport cannot order (<see cref="TransportCapabilities.Ordering"/> is <see cref="OrderingModel.None"/>, as for Azure Storage Queues).
    /// Does not combine with <c>SubscribeBatch</c> or <see cref="FailurePolicies.BrokerManaged"/>. A key stays parked for as long as its head
    /// message keeps failing with a retry decision, so a policy that never gives up blocks the key. Default <see langword="false"/>.
    /// </summary>
    public bool OrderedByKey { get; set; }

    /// <summary>
    /// Whether the subscription's consumer uses the message store. Default <see langword="true"/>. Set <see langword="false"/> for a
    /// consumer with no database: no transaction is opened, the only dedupe is that the handler is idempotent, and a handler that
    /// publishes, schedules or stages fails with an explanatory error. See <see cref="MessageConsumerOptions.UseMessageStore"/>.
    /// </summary>
    public bool UseMessageStore { get; set; } = true;

    /// <summary>How duplicates are detected. Defaults to <see cref="DedupeStrategies.Inbox"/>. With <see cref="UseMessageStore"/> false, leave it at the default or use <see cref="DedupeStrategies.HandlerIsIdempotent"/>.</summary>
    public IDedupeStrategy Dedupe { get; set; } = DedupeStrategies.Inbox;

    /// <summary>
    /// Decides what happens to a delivery whose handler or <see cref="OnSucceeded"/> hook threw: <see cref="FailurePolicies.ExponentialRetry"/>,
    /// <see cref="FailurePolicies.BrokerManaged"/> or <see cref="FailurePolicies.Custom"/>. When <see langword="null"/>, exponential retry with the three settings below.
    /// When set, those settings are ignored.
    /// </summary>
    public IFailurePolicy? FailurePolicy { get; set; }

    /// <summary>The delivery count at which a failing message is rejected. Default 5. Used only when <see cref="FailurePolicy"/> is <see langword="null"/>.</summary>
    public int MaxDeliveryAttempts { get; set; } = 5;

    /// <summary>The redelivery delay after the first failure. Doubles with each delivery. Default one second. Not negative. Used only when <see cref="FailurePolicy"/> is <see langword="null"/>.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest redelivery delay. Default 30 seconds. Not negative. Used only when <see cref="FailurePolicy"/> is <see langword="null"/>.</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Pauses receiving while the handlers of this subscription keep failing. <see langword="null"/>, the default, never pauses. Needs the
    /// receivers of <c>UseHost()</c>; it has no effect where another host delivers the messages, such as an Azure Functions trigger.
    /// </summary>
    public CircuitBreakerOptions? CircuitBreaker { get; set; }

    /// <summary>Runs after the handlers succeeded and committed, before the message is settled. See <see cref="MessageConsumerOptions.OnSucceeded"/>.</summary>
    public Func<ConsumerSucceededContext, CancellationToken, ValueTask>? OnSucceeded { get; set; }

    /// <summary>Runs before a failed message is abandoned or rejected. See <see cref="MessageConsumerOptions.OnFailed"/>.</summary>
    public Func<ConsumerFailedContext, CancellationToken, ValueTask>? OnFailed { get; set; }

    /// <summary>Parks every rejected message in the store's quarantine before it is settled. See <see cref="MessageConsumerOptions.QuarantineRejected"/> and <see cref="QuarantineService"/>. Default <see langword="false"/>.</summary>
    public bool QuarantineRejected { get; set; }

    /// <summary>How often the message lease is extended while a hook runs, or while an ordered message waits for its key. Default 10 seconds. See <see cref="MessageConsumerOptions.HookLeaseRenewInterval"/>.</summary>
    public TimeSpan HookLeaseRenewInterval { get; set; } = TimeSpan.FromSeconds(10);
}
