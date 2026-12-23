using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sinew.Messaging;

namespace Sinew.Transport.AzureStorageQueues;

/// <summary>
/// A transport over Azure Storage Queues: a cheap, simple queue with real limits. It has no topics, no ordering guarantee, no
/// native duplicate detection and no dead-letter queue; a message holds at most 48 KiB of headers and payload (64 KiB after Base64);
/// a message can be held invisible for at most 7 days. <see cref="Capabilities"/> declares all of that, and configuration that asks
/// for more (ordered routes, topics, consumer groups) is refused when the sender or receiver is created, never degraded silently.
/// </summary>
/// <remarks>
/// <para>
/// Each destination is a queue. Receivers of one queue compete. The delivery count of a message is the service's dequeue count.
/// Use Azure Service Bus when topics, ordering or dead-lettering matter.
/// </para>
/// <para>
/// A settlement's <see cref="SettlementDecision.Description"/> and <see cref="SettlementDecision.Properties"/> are accepted and dropped:
/// a queue message has nowhere to keep them, and a rejected message is deleted. A lock (pop receipt) that is lost when a settlement is
/// attempted is counted in <c>sinew.consumer.lease.lost</c> and logged, and the settlement call returns normally; the service redelivers the message.
/// </para>
/// </remarks>
public sealed class AzureStorageQueuesTransport : ITransport, ITransportTopology
{
    internal static readonly TimeSpan MaxDelay = TimeSpan.FromDays(7);

    private readonly AzureStorageQueuesOptions _options;
    private readonly QueueServiceClient _service;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly StorageQueuesTelemetry _telemetry;
    private readonly ForeignMessageHider _hider;

    /// <summary>Creates the transport. Internal: the registration method is the supported path, and a public constructor would freeze Azure SDK client types in a 1.0 signature.</summary>
    /// <param name="name">The configured transport name.</param>
    /// <param name="clientFactory">
    /// Creates the storage client from the client options the adapter needs. Pass them to the <see cref="QueueServiceClient"/>
    /// constructor; you may change retry and transport settings, but the adapter relies on the Base64 message encoding they set.
    /// </param>
    /// <param name="options">Settings; defaults when <see langword="null"/>.</param>
    /// <param name="time">The clock for polling, renewal and delivery times. Defaults to the system clock.</param>
    /// <param name="meterFactory">Creates the <c>Sinew</c> meter. Optional.</param>
    /// <param name="logger">Receives warnings about lost leases, hidden foreign messages and failed settlements. Optional.</param>
    /// <exception cref="ArgumentException">An option is out of range or inconsistent.</exception>
    internal AzureStorageQueuesTransport(
        string name,
        Func<QueueClientOptions, QueueServiceClient> clientFactory,
        AzureStorageQueuesOptions? options = null,
        TimeProvider? time = null,
        IMeterFactory? meterFactory = null,
        ILogger<AzureStorageQueuesTransport>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(clientFactory);
        _options = options ?? new AzureStorageQueuesOptions();
        Validate(_options);
        Name = name;
        _time = time ?? TimeProvider.System;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _telemetry = new StorageQueuesTelemetry(meterFactory);
        _hider = new ForeignMessageHider(_logger, _options.UndecodableMessageDelay);
        _service = clientFactory(CreateClientOptions());
        Capabilities = new TransportCapabilities(
            SettlementModel.PerMessage, OrderingModel.None, NativeDeduplication: false, DeduplicationWindow: null,
            NativeDelayedDelivery: true, MaxDelay: MaxDelay, NativeDeadLetter: false, LeaseRenewal: true,
            MaxMessageBytes: MessageFrame.MaxFrameBytes, BrokerSideFiltering: false, PerKeyOrderingAcrossConsumers: false);
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public TransportCapabilities Capabilities { get; }

    /// <inheritdoc />
    public async ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(route);
        ct.ThrowIfCancellationRequested();
        if (route.Ordered)
        {
            throw new NotSupportedException(
                $"Route '{route.Route}' asks for per-key ordering. Azure Storage Queues does not guarantee order, and competing receivers interleave messages. " +
                "Use Azure Service Bus with sessions for ordered routes, or give each partition its own queue and an unordered route.");
        }

        if (route.TopicTemplate is not null)
        {
            throw new NotSupportedException(
                $"Route '{route.Route}' uses the topic template '{route.TopicTemplate}'. Azure Storage Queues has no topics or fan-out. " +
                "Route the message to a queue, or use Azure Service Bus topics.");
        }

        var queueName = ResolveQueueName(route.Destination);
        var queue = _service.GetQueueClient(queueName);
        await EnsureQueueAsync(queue, queueName, ct).ConfigureAwait(false);
        return new StorageQueueSender(queue, _time);
    }

    /// <inheritdoc />
    public async ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(sink);
        ct.ThrowIfCancellationRequested();
        ValidateSubscription(subscription);

        var queueName = ResolveQueueName(subscription.Source);
        var queue = _service.GetQueueClient(queueName);
        await EnsureQueueAsync(queue, queueName, ct).ConfigureAwait(false);
        return new StorageQueueReceiver(queue, sink, subscription.MaxInFlight, _options, _time, _logger, _telemetry, _hider);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => default;

    /// <inheritdoc />
    IReadOnlyList<EntityAccess> ITransportTopology.DescribeSender(SenderDescriptor route) =>
        [new(EntityRight.Send, "queue", ResolveQueueName(route.Destination))];

    /// <inheritdoc />
    IReadOnlyList<EntityAccess> ITransportTopology.DescribeReceiver(SubscriptionDescriptor subscription) =>
        [new(EntityRight.Receive, "queue", ResolveQueueName(subscription.Source))];

    internal string ResolveQueueName(string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var name = _options.QueueNames.TryGetValue(destination, out var mapped) ? mapped : _options.QueueNamePrefix + destination;
        QueueNameRules.EnsureValid(name, destination);
        return name;
    }

    private void ValidateSubscription(SubscriptionDescriptor subscription)
    {
        if (subscription.Mode != ConsumerMode.Competing)
        {
            throw new NotSupportedException(
                $"Subscription '{subscription.Subscription}' asks for {subscription.Mode}. Azure Storage Queues supports only {nameof(ConsumerMode.Competing)}: " +
                "receivers of one queue compete, and there is no consumer group, share group or broadcast. Use Azure Service Bus topics for fan-out.");
        }

        if (subscription.TopicPatterns.Count > 0)
        {
            throw new NotSupportedException(
                $"Subscription '{subscription.Subscription}' asks for topic patterns. Azure Storage Queues has no topics and no broker-side filtering. " +
                "Leave the patterns empty and filter in the consumer, or use Azure Service Bus.");
        }

        if (subscription.Ordered)
        {
            throw new NotSupportedException(
                $"Subscription '{subscription.Subscription}' asks for per-key ordering. Azure Storage Queues does not guarantee order. " +
                "Use Azure Service Bus with sessions, or give each partition its own queue and an unordered subscription.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(subscription.MaxInFlight, 1, nameof(subscription));
        if (subscription.HandlerTimeout is { } timeout && timeout > _options.MaxLeaseRenewal)
        {
            throw new InvalidOperationException(
                $"Subscription '{subscription.Subscription}' allows handlers {timeout}, but the lease is renewed for at most {_options.MaxLeaseRenewal} " +
                $"({nameof(AzureStorageQueuesOptions.MaxLeaseRenewal)}). A handler that runs longer is cancelled and its message redelivered. Raise the option or shorten the handler timeout.");
        }
    }

    private async ValueTask EnsureQueueAsync(QueueClient queue, string queueName, CancellationToken ct)
    {
        if (_options.CreateQueuesIfMissing)
        {
            await queue.CreateIfNotExistsAsync(cancellationToken: ct).ConfigureAwait(false);
            return;
        }

        if (!(await queue.ExistsAsync(ct).ConfigureAwait(false)).Value)
        {
            throw new InvalidOperationException(
                $"Queue '{queueName}' does not exist and {nameof(AzureStorageQueuesOptions.CreateQueuesIfMissing)} is off. Create the queue, or turn the option on.");
        }
    }

    private QueueClientOptions CreateClientOptions()
    {
        // Base64 is what lets arbitrary payload bytes travel as queue message text, and what makes the 48 KiB frame limit exact.
        var clientOptions = new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 };

        // The client raises this for text that is not Base64 and drops the message from the result; without a handler it would
        // reappear unnoticed at every poll.
        clientOptions.MessageDecodingFailed += async args =>
        {
            if (args.ReceivedMessage is { } message)
            {
                await _hider.HideAsync(args.Queue, message, "The message text is not Base64.", args.CancellationToken).ConfigureAwait(false);
            }
        };
        return clientOptions;
    }

    private static void Validate(AzureStorageQueuesOptions options)
    {
        var oneSecond = TimeSpan.FromSeconds(1);
        if (options.VisibilityTimeout < oneSecond || options.VisibilityTimeout > MaxDelay)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.VisibilityTimeout, $"{nameof(AzureStorageQueuesOptions.VisibilityTimeout)} must be 1 second to 7 days: Storage Queues counts whole seconds and caps the timeout at 7 days.");
        }

        if (options.MaxLeaseRenewal < options.VisibilityTimeout)
        {
            throw new ArgumentException(
                $"{nameof(AzureStorageQueuesOptions.MaxLeaseRenewal)} ({options.MaxLeaseRenewal}) is shorter than {nameof(AzureStorageQueuesOptions.VisibilityTimeout)} ({options.VisibilityTimeout}), so no renewal could ever happen. Raise it.",
                nameof(options));
        }

        if (options.MinPollInterval <= TimeSpan.Zero || options.MaxPollInterval < options.MinPollInterval)
        {
            throw new ArgumentException(
                $"{nameof(AzureStorageQueuesOptions.MinPollInterval)} must be positive and not above {nameof(AzureStorageQueuesOptions.MaxPollInterval)}.", nameof(options));
        }

        if (options.UndecodableMessageDelay < oneSecond || options.UndecodableMessageDelay > MaxDelay)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.UndecodableMessageDelay, $"{nameof(AzureStorageQueuesOptions.UndecodableMessageDelay)} must be 1 second to 7 days.");
        }
    }
}
