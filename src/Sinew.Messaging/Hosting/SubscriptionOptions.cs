using System;

namespace Sinew.Messaging;

/// <summary>Settings of one subscription. Passed to <see cref="SinewMessagingBuilder.Subscribe"/>.</summary>
public sealed class SubscriptionOptions
{
    /// <summary>The most messages of this subscription handled at once. Default 1, which also keeps per-key order within the subscription.</summary>
    public int MaxInFlight { get; set; } = 1;

    /// <summary>How duplicates are detected. Defaults to <see cref="DedupeStrategies.Inbox"/>.</summary>
    public IDedupeStrategy Dedupe { get; set; } = DedupeStrategies.Inbox;

    /// <summary>The delivery count at which a failing message is rejected. Default 5.</summary>
    public int MaxDeliveryAttempts { get; set; } = 5;

    /// <summary>The redelivery delay after the first failure. Doubles with each delivery. Default one second.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest redelivery delay. Default 30 seconds.</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromSeconds(30);
}
