using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs.Producer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sinew.Messaging;

namespace Sinew.Transport.AzureEventHubs;

/// <summary>
/// A transport over Azure Event Hubs. An event hub is an ordered log, not a queue: the ordering key becomes the partition key, instances of
/// one consumer share the partitions of its consumer group, and the position in each partition is kept as a checkpoint in Blob Storage.
/// <see cref="Capabilities"/> declares what that gives, and configuration that asks for more (delayed delivery, topic filters, broadcast)
/// is refused, never degraded silently.
/// </summary>
/// <remarks>
/// <para>
/// Delivery is at least once. The checkpoint of a partition never passes an event that is not settled, so after a crash, or when a
/// partition moves to another instance, the events after the last saved checkpoint are delivered again, including ones that were handled.
/// </para>
/// <para>
/// A retry is held in this process and delivered again after its delay, while later events proceed (or, on an ordered subscription, later
/// events of other partition keys). The delivery count is kept in this process too: it starts at 1 again after a restart or when the
/// partition moves. Event Hubs has no dead-letter queue, so a rejected event is logged and skipped; it stays in the event hub until its
/// retention ends, and the consumer's quarantine store is what keeps it for an operator.
/// </para>
/// </remarks>
public sealed class AzureEventHubsTransport : ITransport, ITransportTopology
{
    private readonly IEventHubsConnector _connector;
    private readonly AzureEventHubsOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly EventHubsTelemetry _telemetry;
    private readonly EventHubsEntities _entities;

    // Protects _producers and _groupOwners.
    private readonly Lock _gate = new();
    private readonly Dictionary<string, EventHubProducerClient> _producers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Source, string Subscription)> _groupOwners = new(StringComparer.OrdinalIgnoreCase);

    internal AzureEventHubsTransport(
        string name, IEventHubsConnector connector, AzureEventHubsOptions options, TimeProvider? time = null, IMeterFactory? meterFactory = null, ILogger<AzureEventHubsTransport>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        OptionsCheck.Require(options);
        Name = name;
        _connector = connector;
        _options = options;
        _time = time ?? TimeProvider.System;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _telemetry = new EventHubsTelemetry(meterFactory);
        _entities = new EventHubsEntities(connector, Producer, options.CreateCheckpointContainer);
        Capabilities = new TransportCapabilities(
            SettlementModel.Offset,
            OrderingModel.PartitionKey,
            NativeDeduplication: false,
            DeduplicationWindow: null,
            NativeDelayedDelivery: false,
            MaxDelay: null,
            NativeDeadLetter: false,
            LeaseRenewal: false,
            MaxMessageBytes: options.MaxMessageBytes,
            BrokerSideFiltering: false,
            PerKeyOrderingAcrossConsumers: true) { MaxBatchSize = options.MaxUnsettledEvents };
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public TransportCapabilities Capabilities { get; }

    /// <summary>
    /// Checks that every event hub named in <see cref="AzureEventHubsOptions.Hub"/> or <see cref="AzureEventHubsOptions.ConsumerGroup"/>
    /// exists, and the checkpoint container when a consumer group is mapped. Runs at host start through a hosted service. The roles for
    /// sending and receiving are enough for it. A consumer group is checked when its receiver starts, which is during host start too.
    /// </summary>
    /// <param name="ct">Cancels the check.</param>
    /// <returns>A task that completes when every entity was found.</returns>
    /// <exception cref="EventHubsTopologyException">An entity is missing or cannot be read.</exception>
    public async ValueTask CheckTopologyAsync(CancellationToken ct)
    {
        foreach (var mapping in _options.Hubs)
        {
            await _entities.RequireHubAsync(mapping.HubName, ct).ConfigureAwait(false);
        }

        foreach (var mapping in _options.ConsumerGroups)
        {
            await _entities.RequireHubAsync(HubFor(mapping.Destination), ct).ConfigureAwait(false);
        }

        if (_options.ConsumerGroups.Count > 0)
        {
            await _entities.RequireCheckpointContainerAsync(ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(route);
        ct.ThrowIfCancellationRequested();
        if (route.TopicTemplate is not null)
        {
            throw new NotSupportedException(
                $"Route '{route.Route}' uses the topic template '{route.TopicTemplate}'. The Event Hubs transport has no topic templates: a destination is one event hub. " +
                "Filter in the consumer, or use one destination per topic value.");
        }

        var hub = HubFor(route.Destination);
        await _entities.RequireHubAsync(hub, ct).ConfigureAwait(false);
        return new EventHubsSender(Producer(hub), _time);
    }

    /// <inheritdoc />
    public async ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(sink);
        ct.ThrowIfCancellationRequested();
        RequireSupported(subscription);
        var hub = HubFor(subscription.Source);
        var group = GroupFor(subscription.Source, subscription.Subscription);
        ClaimGroup(hub, group, subscription);
        await _entities.RequireHubAsync(hub, ct).ConfigureAwait(false);
        await _entities.RequireCheckpointContainerAsync(ct).ConfigureAwait(false);

        var context = new ConsumerContext(hub, group, sink, subscription.Ordered, subscription.MaxInFlight, _options, _time, _logger, _telemetry);
        return new EventHubsReceiver(context, listener => _connector.CreateSource(hub, group, listener), Producer(hub));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        EventHubProducerClient[] producers;
        lock (_gate)
        {
            producers = [.. _producers.Values];
            _producers.Clear();
        }

        foreach (var producer in producers)
        {
            await producer.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    IReadOnlyList<EntityAccess> ITransportTopology.DescribeSender(SenderDescriptor route) =>
        [new(EntityRight.Send, "event hub", HubFor(route.Destination))];

    /// <inheritdoc />
    IReadOnlyList<EntityAccess> ITransportTopology.DescribeReceiver(SubscriptionDescriptor subscription) =>
        [new(EntityRight.Receive, "consumer group", $"{HubFor(subscription.Source)}/{GroupFor(subscription.Source, subscription.Subscription)}")];

    // One client, and so one connection, per event hub. Its idle cost is nothing: it connects on first use.
    private EventHubProducerClient Producer(string hub)
    {
        lock (_gate)
        {
            if (!_producers.TryGetValue(hub, out var producer))
            {
                producer = _connector.CreateProducer(hub);
                _producers.Add(hub, producer);
            }

            return producer;
        }
    }

    private string HubFor(string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var hub = _options.Hubs.FirstOrDefault(m => m.Destination == destination)?.HubName ?? destination;
        EntityNames.RequireHub(hub, nameof(destination));
        return hub;
    }

    private string GroupFor(string destination, string consumer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        var group = _options.ConsumerGroups.FirstOrDefault(m => m.Destination == destination && m.Consumer == consumer)?.GroupName ?? consumer;
        EntityNames.RequireConsumerGroup(group, nameof(consumer));
        return group;
    }

    // Two consumers in one group would split its partitions between them, so each would silently miss events.
    private void ClaimGroup(string hub, string group, SubscriptionDescriptor subscription)
    {
        var claim = (subscription.Source, subscription.Subscription);
        lock (_gate)
        {
            if (!_groupOwners.TryAdd(hub + "/" + group, claim) && _groupOwners[hub + "/" + group] is var owner && owner != claim)
            {
                throw new InvalidOperationException(
                    $"Subscription '{subscription.Subscription}' and subscription '{owner.Subscription}' both read event hub '{hub}' through consumer group '{group}'. " +
                    "They would share its partitions and each would miss events. Give each its own consumer group with ConsumerGroup(destination, consumer, consumerGroup).");
            }
        }
    }

    private static void RequireSupported(SubscriptionDescriptor subscription)
    {
        if (subscription.Mode is not (ConsumerMode.Competing or ConsumerMode.ConsumerGroup))
        {
            throw new NotSupportedException(
                $"Subscription '{subscription.Subscription}' asks for {subscription.Mode}. The Event Hubs transport supports {nameof(ConsumerMode.Competing)} and {nameof(ConsumerMode.ConsumerGroup)}, " +
                "which are the same here: instances share the partitions of one consumer group. Give each service its own consumer group.");
        }

        if (subscription.TopicPatterns.Count > 0)
        {
            throw new NotSupportedException(
                $"Subscription '{subscription.Subscription}' asks for topic patterns. Event Hubs does not filter events. Leave the patterns empty and filter in the consumer.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(subscription.MaxInFlight, 1, nameof(subscription));
    }
}
