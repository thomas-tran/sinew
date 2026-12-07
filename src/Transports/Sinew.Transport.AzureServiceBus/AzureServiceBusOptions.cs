using System;
using System.Collections.Generic;

namespace Sinew.Transport.AzureServiceBus;

/// <summary>What the transport does about the queues, topics and subscriptions it uses.</summary>
public enum ServiceBusTopologyMode
{
    /// <summary>
    /// The default. The transport creates nothing. Before it sends or receives it reads each entity with the management API and fails
    /// with the entity name when one is missing or its settings do not fit (sessions, duplicate detection, lock duration). Reading
    /// needs the management right, <c>Azure Service Bus Data Owner</c> or a custom role with the same actions.
    /// </summary>
    Existing,

    /// <summary>
    /// Creates every missing entity with the settings in <see cref="AzureServiceBusOptions"/> and then checks it like <see cref="Existing"/>
    /// does. An entity that already exists is never changed. For development and for deployments where the application owns its
    /// entities; needs the management right.
    /// </summary>
    CreateMissing,

    /// <summary>
    /// Creates nothing and checks nothing, so the identity needs only the send and receive rights. A missing entity or a setting that
    /// does not fit shows up as a broker error when the first message is sent or received, not at startup.
    /// </summary>
    ExistingUnchecked,
}

/// <summary>Settings for <see cref="AzureServiceBusTransport"/>.</summary>
/// <remarks>
/// A logical destination (the name given to <c>AddContract</c> and <c>Subscribe</c>) is a queue unless it is mapped to a topic with
/// <see cref="Topic"/>. A destination that is not mapped is a queue with the same name, without sessions.
/// </remarks>
public sealed class AzureServiceBusOptions
{
    private readonly List<ServiceBusDestination> _destinations = [];
    private readonly List<ServiceBusSubscriptionMapping> _subscriptions = [];

    /// <summary>What to do about missing entities. Default <see cref="ServiceBusTopologyMode.Existing"/>: nothing is created.</summary>
    public ServiceBusTopologyMode Topology { get; set; } = ServiceBusTopologyMode.Existing;

    /// <summary>
    /// How often the lock of a message (or of a session) is renewed while a handler runs. It must be at most half of the entity's lock
    /// duration, which the topology check enforces. Default 20 seconds, which fits the service default lock of 60 seconds.
    /// </summary>
    public TimeSpan LockRenewInterval { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The longest a lock is renewed. After it the handler's token is cancelled and the message becomes available again, so a stuck handler
    /// cannot hold a message for ever. It also bounds a delayed retry that is held under its lock. Default 30 minutes.
    /// </summary>
    public TimeSpan MaxLockRenewal { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>The lock duration of entities created in <see cref="ServiceBusTopologyMode.CreateMissing"/> mode, 5 seconds to 5 minutes. Default 60 seconds.</summary>
    public TimeSpan LockDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The delivery count after which Service Bus dead-letters a message, for entities created in <see cref="ServiceBusTopologyMode.CreateMissing"/> mode. Default 10.</summary>
    public int MaxDeliveryCount { get; set; } = 10;

    /// <summary>
    /// The duplicate detection window the service relies on, 20 seconds to 7 days, or <see langword="null"/> (the default) when it does not.
    /// The transport always sends the envelope ID as the message ID, so an entity with duplicate detection drops a second send with the
    /// same ID inside its window. When this is set, the transport declares native duplicate detection in its capabilities, the topology
    /// check requires each sending entity to have duplicate detection with a window at least this long, and
    /// <see cref="ServiceBusTopologyMode.CreateMissing"/> creates entities with it. Duplicate detection is not available on the Basic tier.
    /// </summary>
    public TimeSpan? DuplicateDetectionWindow { get; set; }

    /// <summary>
    /// The largest message the namespace accepts, in bytes, declared in the capabilities. Default 256 KiB (Standard tier and the emulator).
    /// Raise it only for a Premium namespace configured for larger messages. The service counts headers and properties too.
    /// </summary>
    public int MaxMessageBytes { get; set; } = 256 * 1024;

    /// <summary>
    /// How many messages the client fetches ahead. Default 0: a receive asks only for as many messages as there are free slots, so a
    /// fetched message never waits for a handler while its lock runs down. Prefetched messages are locked from the moment they are fetched.
    /// </summary>
    public int PrefetchCount { get; set; }

    /// <summary>How long one receive call waits for a message before it is repeated. Default 5 seconds.</summary>
    public TimeSpan ReceiveWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a session with no further message is held before it is released and the next session is accepted. Default 5 seconds.</summary>
    public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The first wait after a failed receive. It doubles on each failure up to <see cref="MaxFailureBackoff"/>. Default 500 milliseconds.</summary>
    public TimeSpan MinFailureBackoff { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The longest wait after a failed receive. Default 30 seconds.</summary>
    public TimeSpan MaxFailureBackoff { get; set; } = TimeSpan.FromSeconds(30);

    internal IReadOnlyList<ServiceBusDestination> Destinations => _destinations;

    internal IReadOnlyList<ServiceBusSubscriptionMapping> SubscriptionMappings => _subscriptions;

    /// <summary>Maps a destination to a queue.</summary>
    /// <param name="destination">The logical destination.</param>
    /// <param name="queueName">The queue name, or <see langword="null"/> for the destination name.</param>
    /// <param name="requiresSession">Whether the queue has sessions enabled. Needed for per-key ordering: the ordering key is the session ID.</param>
    /// <returns>These options.</returns>
    /// <exception cref="InvalidOperationException">The destination is already mapped.</exception>
    public AzureServiceBusOptions Queue(string destination, string? queueName = null, bool requiresSession = false) =>
        Add(new ServiceBusDestination(destination, ServiceBusEntityKind.Queue, queueName ?? destination, requiresSession));

    /// <summary>Maps a destination to a topic. Receivers read it through a subscription named after the consumer unless <see cref="Subscription"/> says otherwise.</summary>
    /// <param name="destination">The logical destination.</param>
    /// <param name="topicName">The topic name, or <see langword="null"/> for the destination name.</param>
    /// <param name="requiresSession">Whether the subscriptions have sessions enabled.</param>
    /// <returns>These options.</returns>
    /// <exception cref="InvalidOperationException">The destination is already mapped.</exception>
    public AzureServiceBusOptions Topic(string destination, string? topicName = null, bool requiresSession = false) =>
        Add(new ServiceBusDestination(destination, ServiceBusEntityKind.Topic, topicName ?? destination, requiresSession));

    /// <summary>
    /// Declares a subscription of a topic destination, so the topology check (and <see cref="ServiceBusTopologyMode.CreateMissing"/>) covers
    /// it at startup even before a receiver for it exists, and maps a consumer name to a subscription name.
    /// </summary>
    /// <param name="destination">The logical destination, mapped with <see cref="Topic"/>.</param>
    /// <param name="consumer">The consumer name given to <c>Subscribe</c>.</param>
    /// <param name="subscriptionName">The subscription name, or <see langword="null"/> for the consumer name.</param>
    /// <returns>These options.</returns>
    public AzureServiceBusOptions Subscription(string destination, string consumer, string? subscriptionName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        _subscriptions.Add(new ServiceBusSubscriptionMapping(destination, consumer, subscriptionName ?? consumer));
        return this;
    }

    private AzureServiceBusOptions Add(ServiceBusDestination destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination.Destination);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination.EntityName);
        if (_destinations.Exists(d => string.Equals(d.Destination, destination.Destination, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"Destination '{destination.Destination}' is already mapped to a queue or topic. A destination has one entity.");
        }

        _destinations.Add(destination);
        return this;
    }
}

internal enum ServiceBusEntityKind
{
    Queue,
    Topic,
}

internal sealed record ServiceBusDestination(string Destination, ServiceBusEntityKind Kind, string EntityName, bool RequiresSession);

internal sealed record ServiceBusSubscriptionMapping(string Destination, string Consumer, string SubscriptionName);
