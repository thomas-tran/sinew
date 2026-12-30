using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace Sinew.Transport.RabbitMq;

/// <summary>What the transport does with the queues and exchanges on the broker.</summary>
public enum RabbitMqTopologyMode
{
    /// <summary>Declares every queue and exchange it uses. A declaration that differs from what is on the broker fails with the broker's own error.</summary>
    CreateMissing,

    /// <summary>Declares nothing. At startup it checks that every queue and exchange exists, including the retry and dead-letter queues, and fails naming the first that does not.</summary>
    Existing,

    /// <summary>Declares nothing and checks nothing. A missing queue shows up as an error when the first message is sent or received.</summary>
    ExistingUnchecked,
}

/// <summary>The type of queue the transport declares.</summary>
public enum RabbitMqQueueType
{
    /// <summary>Replicated, durable, with a native delivery count. The default.</summary>
    Quorum,

    /// <summary>Not replicated. The broker does not count deliveries, so the delivery count is 1 for a first delivery and 2 after any redelivery.</summary>
    Classic,
}

/// <summary>Settings for the RabbitMQ transport.</summary>
public sealed class RabbitMqOptions
{
    private readonly List<RabbitMqDestination> _destinations = [];
    private readonly List<RabbitMqSubscriptionMapping> _subscriptions = [];
    private readonly HashSet<string> _boundQueueRequired = new(StringComparer.Ordinal);

    /// <summary>What the transport does with queues and exchanges. Defaults to <see cref="RabbitMqTopologyMode.CreateMissing"/>.</summary>
    public RabbitMqTopologyMode Topology { get; set; } = RabbitMqTopologyMode.CreateMissing;

    /// <summary>The queue type declared in <see cref="RabbitMqTopologyMode.CreateMissing"/> mode. Defaults to <see cref="RabbitMqQueueType.Quorum"/>.</summary>
    public RabbitMqQueueType QueueType { get; set; } = RabbitMqQueueType.Quorum;

    /// <summary>
    /// The largest message the transport sends, payload and headers together. RabbitMQ refuses a message above its own limit
    /// (<c>max_message_size</c>, 16 MiB by default) by closing the connection, so the transport refuses first. Defaults to 16 MiB.
    /// </summary>
    public int MaxMessageBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>
    /// The delays a retry can wait, shortest first. A retry waits in a queue whose message TTL is the smallest delay that is not
    /// shorter than the one asked for, so a retry never arrives early and may arrive late by up to the gap between two steps; a delay
    /// above the last step waits the last step. One queue per step is declared for each queue that is consumed. Defaults to 1 second,
    /// 5 seconds, 30 seconds, 2 minutes, 10 minutes and 1 hour.
    /// </summary>
    public IList<TimeSpan> RetryDelays { get; } = new List<TimeSpan>
    {
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1),
    };

    /// <summary>
    /// Keeps rejected messages in a <c>.dead</c> queue next to the consumed queue, with the reason, description and properties of the rejection as headers.
    /// When off, a rejected message is acknowledged and dropped. Defaults to <see langword="true"/>.
    /// </summary>
    public bool DeadLetterQueue { get; set; } = true;

    /// <summary>
    /// How long a message waits after its handler failed before settling (the handler threw). Defaults to 1 second. Without a wait a message
    /// that always fails would be redelivered in a tight loop.
    /// </summary>
    public TimeSpan HandlerFailureDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The longest an ordered subscription holds a message for a retry. An ordered queue must not deliver later messages first, so it waits in
    /// the consumer; the broker closes a channel that holds a message unacknowledged longer than its <c>consumer_timeout</c> (30 minutes by default).
    /// A longer delay waits this long. Defaults to 20 minutes.
    /// </summary>
    public TimeSpan MaxHeldRetry { get; set; } = TimeSpan.FromMinutes(20);

    internal IReadOnlyList<RabbitMqDestination> Destinations => new ReadOnlyCollection<RabbitMqDestination>(_destinations);

    internal IReadOnlyList<RabbitMqSubscriptionMapping> SubscriptionMappings => new ReadOnlyCollection<RabbitMqSubscriptionMapping>(_subscriptions);

    internal IReadOnlySet<string> BoundQueueRequired => _boundQueueRequired;

    /// <summary>Maps a destination to a queue. A destination that is not mapped is a queue with the destination's name.</summary>
    /// <param name="destination">The Sinew destination.</param>
    /// <param name="queueName">The queue name on the broker. Defaults to the destination.</param>
    /// <returns>The same options.</returns>
    public RabbitMqOptions Queue(string destination, string? queueName = null) =>
        Add(new RabbitMqDestination(destination, RabbitMqEntityKind.Queue, queueName ?? destination));

    /// <summary>
    /// Maps a destination to a fan-out exchange. A sender publishes to the exchange; each consumer reads its own queue, named after the exchange and
    /// the consumer, which is bound to the exchange.
    /// </summary>
    /// <param name="destination">The Sinew destination.</param>
    /// <param name="exchangeName">The exchange name on the broker. Defaults to the destination.</param>
    /// <returns>The same options.</returns>
    public RabbitMqOptions Exchange(string destination, string? exchangeName = null) =>
        Add(new RabbitMqDestination(destination, RabbitMqEntityKind.Exchange, exchangeName ?? destination));

    /// <summary>Names the queue a consumer reads for a fan-out destination. Without it the queue is <c>exchange.consumer</c>.</summary>
    /// <param name="destination">The Sinew destination, mapped with <see cref="Exchange"/>.</param>
    /// <param name="consumer">The consumer name that subscribes to it.</param>
    /// <param name="queueName">The queue name on the broker.</param>
    /// <returns>The same options.</returns>
    public RabbitMqOptions Subscription(string destination, string consumer, string queueName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        ArgumentException.ThrowIfNullOrWhiteSpace(queueName);
        _subscriptions.Add(new RabbitMqSubscriptionMapping(destination, consumer, queueName));
        return this;
    }

    /// <summary>
    /// Makes a send to an exchange fail while no queue is bound to it, so the outbox keeps the message and sends it again. Without this the broker
    /// accepts the message and drops it. Use it for a message that must reach a consumer, not for one that may have none: the relay holds back the
    /// later messages of the same outbox shard until a queue is bound. One bound queue is enough, so a second consumer that has not bound its queue
    /// yet still misses the message.
    /// </summary>
    /// <param name="destination">The Sinew destination, mapped with <see cref="Exchange"/> before or after this call. A send to a queue always fails when the queue is missing.</param>
    /// <returns>The same options.</returns>
    public RabbitMqOptions RequireBoundQueue(string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        _boundQueueRequired.Add(destination);
        return this;
    }

    private RabbitMqOptions Add(RabbitMqDestination destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination.Destination);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination.EntityName);
        if (_destinations.Exists(d => string.Equals(d.Destination, destination.Destination, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"Destination '{destination.Destination}' is already mapped to a queue or an exchange. A destination has one entity.");
        }

        _destinations.Add(destination);
        return this;
    }
}

internal enum RabbitMqEntityKind
{
    Queue,
    Exchange,
}

internal sealed record RabbitMqDestination(string Destination, RabbitMqEntityKind Kind, string EntityName);

internal sealed record RabbitMqSubscriptionMapping(string Destination, string Consumer, string QueueName);
