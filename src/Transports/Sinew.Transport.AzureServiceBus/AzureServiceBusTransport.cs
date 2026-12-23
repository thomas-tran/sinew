using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus;

/// <summary>
/// A transport over Azure Service Bus: queues, and topics with subscriptions, with native duplicate detection (when the entity has it and
/// <see cref="AzureServiceBusOptions.DuplicateDetectionWindow"/> says the service relies on it), dead-lettering that keeps the reject
/// reason and description, scheduled delivery, lock renewal, and sessions for per-key ordering. <see cref="Capabilities"/> declares
/// what the configuration gives, and configuration that asks for more (ordered routes without a session destination, topic filters,
/// broadcast) is refused when the sender or receiver is created, never degraded silently.
/// </summary>
/// <remarks>
/// <para>
/// Each logical destination maps to a queue or a topic (see <see cref="AzureServiceBusOptions"/>). Receivers of one queue or subscription
/// compete. The envelope ID is sent as the message ID. A rejected message is dead-lettered with the reject reason as the dead-letter
/// reason, and the decision's <see cref="SettlementDecision.Description"/> and <see cref="SettlementDecision.Properties"/> as the
/// dead-letter error description and properties. Those details are dropped for a retry or a completion. A lock that is lost when a
/// settlement is attempted is counted in <c>sinew.consumer.lease.lost</c> and logged, and the settlement call returns normally; the
/// service redelivers the message.
/// </para>
/// <para>
/// A delayed <see cref="SettlementKind.RetryLater"/> on a queue without sessions sends a scheduled copy under a new message ID and
/// completes the original, so other messages proceed meanwhile; the delivery count carries over. On a subscription or with sessions the
/// receiver instead holds the lock (renewed) for the delay and then abandons the message, which keeps its place in the order and uses the
/// service's own delivery count, at the cost of a slot for the delay. A retry without a delay is an abandon.
/// </para>
/// <para>
/// The transport owns the <see cref="ServiceBusClient"/> it is given and disposes it.
/// </para>
/// </remarks>
public sealed class AzureServiceBusTransport : ITransport, ITransportTopology
{
    private readonly AzureServiceBusOptions _options;
    private readonly ServiceBusClient _client;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ServiceBusTelemetry _telemetry;
    private readonly ServiceBusTopology _topology;
    private readonly Dictionary<string, ServiceBusDestination> _destinations;
    private readonly Dictionary<(string Destination, string Consumer), string> _subscriptionNames;

    /// <summary>Creates the transport. Internal: the registration method is the supported path, and a public constructor would freeze Azure SDK client types in a 1.0 signature.</summary>
    /// <param name="name">The configured transport name.</param>
    /// <param name="client">
    /// The Service Bus client, created with Microsoft Entra ID for a real namespace (see <see cref="AzureServiceBusRegistration"/>). The
    /// transport takes ownership and disposes it.
    /// </param>
    /// <param name="administration">
    /// The management client that reads (and in <see cref="ServiceBusTopologyMode.CreateMissing"/> mode creates) entities. Required unless
    /// <see cref="AzureServiceBusOptions.Topology"/> is <see cref="ServiceBusTopologyMode.ExistingUnchecked"/>.
    /// </param>
    /// <param name="options">Settings; defaults when <see langword="null"/>.</param>
    /// <param name="time">The clock for renewal, backoff and delivery times. Defaults to the system clock.</param>
    /// <param name="meterFactory">Creates the <c>Sinew</c> meter. Optional.</param>
    /// <param name="logger">Receives warnings about lost locks, failed settlements and failed receives. Optional.</param>
    /// <exception cref="ArgumentException">An option is out of range or inconsistent, or the topology is checked and there is no administration client.</exception>
    /// <exception cref="InvalidOperationException">A subscription is declared for a destination that is not a topic.</exception>
    internal AzureServiceBusTransport(
        string name,
        ServiceBusClient client,
        ServiceBusAdministrationClient? administration,
        AzureServiceBusOptions? options = null,
        TimeProvider? time = null,
        IMeterFactory? meterFactory = null,
        ILogger<AzureServiceBusTransport>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(client);
        _options = options ?? new AzureServiceBusOptions();
        Validate(_options, administration);
        Name = name;
        _client = client;
        _time = time ?? TimeProvider.System;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _telemetry = new ServiceBusTelemetry(meterFactory);
        _destinations = _options.Destinations.ToDictionary(d => d.Destination, StringComparer.Ordinal);
        _subscriptionNames = BuildSubscriptionNames(_options, _destinations);
        _topology = new ServiceBusTopology(administration, _options, client.FullyQualifiedNamespace, _logger);
        var sessions = _options.Destinations.Any(d => d.RequiresSession);
        Capabilities = new TransportCapabilities(
            SettlementModel.PerMessage,
            sessions ? OrderingModel.MessageGroup : OrderingModel.None,
            NativeDeduplication: _options.DuplicateDetectionWindow is not null,
            DeduplicationWindow: _options.DuplicateDetectionWindow,
            NativeDelayedDelivery: true,
            MaxDelay: null,
            NativeDeadLetter: true,
            LeaseRenewal: true,
            MaxMessageBytes: _options.MaxMessageBytes,
            BrokerSideFiltering: false,
            PerKeyOrderingAcrossConsumers: sessions);
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public TransportCapabilities Capabilities { get; }

    /// <summary>
    /// Checks every configured queue, topic and declared subscription (<see cref="ServiceBusTopologyMode.Existing"/>), or creates the
    /// missing ones and then checks them (<see cref="ServiceBusTopologyMode.CreateMissing"/>). Does nothing in
    /// <see cref="ServiceBusTopologyMode.ExistingUnchecked"/> mode. Runs at host start through a hosted service, so a topic that only
    /// has senders is checked at startup too and a failure names the entity.
    /// </summary>
    /// <param name="ct">Cancels the check.</param>
    /// <returns>A task that completes when every entity is as configured.</returns>
    /// <exception cref="ServiceBusTopologyException">An entity is missing or does not fit the configuration.</exception>
    public async ValueTask PrepareTopologyAsync(CancellationToken ct)
    {
        foreach (var destination in _options.Destinations)
        {
            if (destination.Kind == ServiceBusEntityKind.Queue)
            {
                await _topology.EnsureQueueAsync(destination, ServiceBusTopology.Role.Send, ct).ConfigureAwait(false);
                await _topology.EnsureQueueAsync(destination, ServiceBusTopology.Role.Receive, ct).ConfigureAwait(false);
                continue;
            }

            await _topology.EnsureTopicAsync(destination, ct).ConfigureAwait(false);
            foreach (var mapping in _options.SubscriptionMappings.Where(m => m.Destination == destination.Destination))
            {
                await _topology.EnsureSubscriptionAsync(destination, mapping.SubscriptionName, ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(route);
        ct.ThrowIfCancellationRequested();
        var destination = Resolve(route.Destination);
        if (route.TopicTemplate is not null)
        {
            throw new NotSupportedException(
                $"Route '{route.Route}' uses the topic template '{route.TopicTemplate}'. The Service Bus transport has no topic templates: a destination is one queue or one topic. " +
                "Map the destination to a topic and filter in the consumer, or use one destination per topic value.");
        }

        RequireSessionsForOrder(route.Ordered, destination, $"Route '{route.Route}'");
        if (destination.Kind == ServiceBusEntityKind.Queue)
        {
            await _topology.EnsureQueueAsync(destination, ServiceBusTopology.Role.Send, ct).ConfigureAwait(false);
        }
        else
        {
            await _topology.EnsureTopicAsync(destination, ct).ConfigureAwait(false);
        }

        return new ServiceBusMessageSender(_client.CreateSender(destination.EntityName), destination, _time);
    }

    /// <inheritdoc />
    public async ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(sink);
        ct.ThrowIfCancellationRequested();
        var destination = Resolve(subscription.Source);
        ValidateSubscription(subscription, destination);

        ReceiveSource source;
        if (destination.Kind == ServiceBusEntityKind.Queue)
        {
            await _topology.EnsureQueueAsync(destination, ServiceBusTopology.Role.Receive, ct).ConfigureAwait(false);
            source = new ReceiveSource(null, destination.EntityName);
        }
        else
        {
            var subscriptionName = SubscriptionName(destination, subscription.Subscription);
            await _topology.EnsureSubscriptionAsync(destination, subscriptionName, ct).ConfigureAwait(false);
            source = new ReceiveSource(destination.EntityName, subscriptionName);
        }

        return new ServiceBusMessageReceiver(
            _client, source, destination.RequiresSession, sink, subscription.MaxInFlight, _options, _time, _logger, _telemetry);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _client.DisposeAsync();

    /// <inheritdoc />
    IReadOnlyList<EntityAccess> ITransportTopology.DescribeSender(SenderDescriptor route)
    {
        var destination = Resolve(route.Destination);
        return [new(EntityRight.Send, destination.Kind == ServiceBusEntityKind.Queue ? "queue" : "topic", destination.EntityName)];
    }

    /// <inheritdoc />
    IReadOnlyList<EntityAccess> ITransportTopology.DescribeReceiver(SubscriptionDescriptor subscription)
    {
        var destination = Resolve(subscription.Source);
        if (destination.Kind == ServiceBusEntityKind.Topic)
        {
            return [new(EntityRight.Receive, "subscription", $"{destination.EntityName}/{SubscriptionName(destination, subscription.Subscription)}")];
        }

        var receive = new EntityAccess(EntityRight.Receive, "queue", destination.EntityName);

        // The receiver of a queue without sessions delays a retry by sending a scheduled copy to the same queue.
        return destination.RequiresSession ? [receive] : [receive, receive with { Right = EntityRight.Send }];
    }

    private string SubscriptionName(ServiceBusDestination destination, string consumer) =>
        _subscriptionNames.GetValueOrDefault((destination.Destination, consumer), consumer);

    private ServiceBusDestination Resolve(string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        return _destinations.TryGetValue(destination, out var mapped)
            ? mapped
            : new ServiceBusDestination(destination, ServiceBusEntityKind.Queue, destination, RequiresSession: false);
    }

    private static void RequireSessionsForOrder(bool ordered, ServiceBusDestination destination, string who)
    {
        if (ordered && !destination.RequiresSession)
        {
            throw new NotSupportedException(
                $"{who} asks for per-key ordering, but destination '{destination.Destination}' is not mapped to an entity with sessions. " +
                $"Service Bus orders per key only with sessions (the ordering key is the session ID). Map it with requiresSession: true on a queue or topic that has sessions enabled, " +
                "or make the route unordered. This transport does not shard.");
        }
    }

    private void ValidateSubscription(SubscriptionDescriptor subscription, ServiceBusDestination destination)
    {
        if (subscription.Mode != ConsumerMode.Competing)
        {
            throw new NotSupportedException(
                $"Subscription '{subscription.Subscription}' asks for {subscription.Mode}. The Service Bus transport supports only {nameof(ConsumerMode.Competing)}: " +
                "receivers of one queue or subscription compete. A per-instance broadcast subscription is not built; give each service its own subscription on a topic.");
        }

        if (subscription.TopicPatterns.Count > 0)
        {
            throw new NotSupportedException(
                $"Subscription '{subscription.Subscription}' asks for topic patterns. The Service Bus transport creates no subscription filters and declares no broker-side filtering. " +
                "Leave the patterns empty and filter in the consumer.");
        }

        RequireSessionsForOrder(subscription.Ordered, destination, $"Subscription '{subscription.Subscription}'");
        ArgumentOutOfRangeException.ThrowIfLessThan(subscription.MaxInFlight, 1, nameof(subscription));
        if (subscription.HandlerTimeout is { } timeout && timeout > _options.MaxLockRenewal)
        {
            throw new InvalidOperationException(
                $"Subscription '{subscription.Subscription}' allows handlers {timeout}, but the lock is renewed for at most {_options.MaxLockRenewal} " +
                $"({nameof(AzureServiceBusOptions.MaxLockRenewal)}). A handler that runs longer is cancelled and its message redelivered. Raise the option or shorten the handler timeout.");
        }
    }

    private static Dictionary<(string, string), string> BuildSubscriptionNames(AzureServiceBusOptions options, Dictionary<string, ServiceBusDestination> destinations)
    {
        var names = new Dictionary<(string, string), string>();
        foreach (var mapping in options.SubscriptionMappings)
        {
            if (!destinations.TryGetValue(mapping.Destination, out var destination) || destination.Kind != ServiceBusEntityKind.Topic)
            {
                throw new InvalidOperationException(
                    $"A subscription '{mapping.SubscriptionName}' is declared for destination '{mapping.Destination}', which is not mapped to a topic. Map it with Topic(\"{mapping.Destination}\", ...) first.");
            }

            names[(mapping.Destination, mapping.Consumer)] = mapping.SubscriptionName;
        }

        return names;
    }

    private static void Validate(AzureServiceBusOptions options, ServiceBusAdministrationClient? administration)
    {
        var name = nameof(options);
        if (options.Topology != ServiceBusTopologyMode.ExistingUnchecked && administration is null)
        {
            throw new ArgumentException(
                $"{nameof(AzureServiceBusOptions.Topology)} is {options.Topology}, which reads the namespace with the management API, but no administration client was given. " +
                $"Pass one, or set {nameof(AzureServiceBusOptions.Topology)} to {nameof(ServiceBusTopologyMode.ExistingUnchecked)}.",
                nameof(administration));
        }

        if (options.LockRenewInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(name, options.LockRenewInterval, $"{nameof(AzureServiceBusOptions.LockRenewInterval)} must be positive.");
        }

        if (options.MaxLockRenewal < options.LockRenewInterval)
        {
            throw new ArgumentException(
                $"{nameof(AzureServiceBusOptions.MaxLockRenewal)} ({options.MaxLockRenewal}) is shorter than {nameof(AzureServiceBusOptions.LockRenewInterval)} ({options.LockRenewInterval}), so no renewal could ever happen. Raise it.",
                name);
        }

        if (options.LockDuration < TimeSpan.FromSeconds(5) || options.LockDuration > TimeSpan.FromMinutes(5))
        {
            throw new ArgumentOutOfRangeException(name, options.LockDuration, $"{nameof(AzureServiceBusOptions.LockDuration)} must be 5 seconds to 5 minutes, the range Service Bus allows.");
        }

        if (options.LockDuration < options.LockRenewInterval * 2)
        {
            throw new ArgumentException(
                $"{nameof(AzureServiceBusOptions.LockDuration)} ({options.LockDuration}) is shorter than twice {nameof(AzureServiceBusOptions.LockRenewInterval)} ({options.LockRenewInterval}). The lock must outlast a slow renewal; shorten the interval or lengthen the lock.",
                name);
        }

        if (options.MaxDeliveryCount < 1)
        {
            throw new ArgumentOutOfRangeException(name, options.MaxDeliveryCount, $"{nameof(AzureServiceBusOptions.MaxDeliveryCount)} must be at least 1.");
        }

        if (options.DuplicateDetectionWindow is { } window && (window < TimeSpan.FromSeconds(20) || window > TimeSpan.FromDays(7)))
        {
            throw new ArgumentOutOfRangeException(name, window, $"{nameof(AzureServiceBusOptions.DuplicateDetectionWindow)} must be 20 seconds to 7 days, the range Service Bus allows.");
        }

        if (options.MaxMessageBytes < 1)
        {
            throw new ArgumentOutOfRangeException(name, options.MaxMessageBytes, $"{nameof(AzureServiceBusOptions.MaxMessageBytes)} must be positive.");
        }

        if (options.PrefetchCount < 0)
        {
            throw new ArgumentOutOfRangeException(name, options.PrefetchCount, $"{nameof(AzureServiceBusOptions.PrefetchCount)} cannot be negative.");
        }

        if (options.ReceiveWait <= TimeSpan.Zero || options.SessionIdleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(name, options.ReceiveWait, $"{nameof(AzureServiceBusOptions.ReceiveWait)} and {nameof(AzureServiceBusOptions.SessionIdleTimeout)} must be positive.");
        }

        if (options.MinFailureBackoff <= TimeSpan.Zero || options.MaxFailureBackoff < options.MinFailureBackoff)
        {
            throw new ArgumentException(
                $"{nameof(AzureServiceBusOptions.MinFailureBackoff)} must be positive and not above {nameof(AzureServiceBusOptions.MaxFailureBackoff)}.", name);
        }
    }
}
