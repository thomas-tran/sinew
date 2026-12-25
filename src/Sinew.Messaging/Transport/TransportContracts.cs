using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>
/// The plug-in boundary between Sinew and a broker. An adapter moves envelopes and reports what its broker does natively;
/// the framework owns delivery guarantees and fills every gap from the service database.
/// </summary>
public interface ITransport : IAsyncDisposable
{
    /// <summary>The configured name, for example <c>events</c>.</summary>
    string Name { get; }

    /// <summary>What the broker does natively. Declare only what the conformance kit verifies.</summary>
    TransportCapabilities Capabilities { get; }

    /// <summary>Creates a sender for a route.</summary>
    /// <param name="route">The route.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>A sender.</returns>
    ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct);

    /// <summary>Creates a receiver that calls <paramref name="sink"/> for each delivered message. Nothing is delivered before <see cref="IReceiver.StartAsync"/>.</summary>
    /// <param name="subscription">The subscription.</param>
    /// <param name="sink">The callback that handles messages and returns a settlement decision.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>A receiver.</returns>
    ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct);
}

/// <summary>Sends envelopes to one route.</summary>
public interface ITransportSender
{
    /// <summary>
    /// Sends a batch. Returns when every envelope is accepted by the broker. Throws <see cref="SendBatchException"/> when
    /// some were not accepted and the adapter knows which; any other exception means the outcome is unknown for the whole batch.
    /// </summary>
    /// <remarks>
    /// The batch is in send order, and the relay keeps an ordering key's order only if the sender accepts a prefix of it: once an envelope
    /// is not accepted, no later envelope of the batch may be. The relay resends from the first failed index and cannot take back a later
    /// envelope the broker already accepted. A sender honours the token: the relay cancels a send that takes longer than half its lease.
    /// </remarks>
    /// <param name="batch">The envelopes. The payload is sent exactly as given.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>A task that completes when the broker accepted the batch.</returns>
    ValueTask SendBatchAsync(ReadOnlyMemory<OutgoingEnvelope> batch, CancellationToken ct);
}

/// <summary>Delivers messages of one subscription to an <see cref="IMessageSink"/>.</summary>
public interface IReceiver : IAsyncDisposable
{
    /// <summary>Starts delivering.</summary>
    /// <param name="ct">Cancels the start.</param>
    /// <returns>A task that completes once delivery has started.</returns>
    ValueTask StartAsync(CancellationToken ct);

    /// <summary>Stops fetching, waits for in-flight messages up to the drain timeout, and returns unfinished ones to the broker.</summary>
    /// <param name="drain">How long to wait and what to do with unfinished messages.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>A task that completes when the receiver has stopped.</returns>
    ValueTask StopAsync(DrainOptions drain, CancellationToken ct);
}

/// <summary>
/// An <see cref="IReceiver"/> that reports when its delivery loop died on its own. Optional: a receiver that does not implement it is
/// started once and never restarted by the consumer host, because the host cannot tell that it stopped delivering.
/// </summary>
public interface IFaultReportingReceiver : IReceiver
{
    /// <summary>
    /// Completes, with the exception that ended it, when the delivery loop stopped without <see cref="IReceiver.StopAsync"/> having been
    /// called: the receiver delivers nothing more and the host should replace it. Never completes for a normal stop. A loop that retries
    /// a transient broker error itself, and keeps running, does not complete it. The task never faults: the exception is its result.
    /// </summary>
    Task<Exception> Faulted { get; }
}

/// <summary>
/// An <see cref="IReceiver"/> that can say how many messages wait in its source. Optional: without it the consumer backlog gauge
/// reports nothing for the subscription. Brokers answer this approximately and with delay, so treat the value as a trend, not a count.
/// </summary>
public interface IBacklogReportingReceiver : IReceiver
{
    /// <summary>The number of messages waiting in the source that this receiver has not received, or <see langword="null"/> when the broker cannot say.</summary>
    /// <param name="ct">Cancels the query.</param>
    /// <returns>The approximate backlog.</returns>
    ValueTask<long?> GetBacklogAsync(CancellationToken ct);
}

/// <summary>The callback an adapter drives for every delivered message.</summary>
public interface IMessageSink
{
    /// <summary>Handles one message and says how to settle it. An exception means the consumer failed before settling: the broker redelivers.</summary>
    /// <param name="envelope">The message, valid until settled.</param>
    /// <param name="ct">Cancelled when the receiver stops.</param>
    /// <returns>The settlement decision.</returns>
    ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct);
}

/// <summary>
/// Settles one delivered message, and renews its lease while it is held. Settling is for a message the sink answered with
/// <see cref="SettlementDecision.Deferred"/>.
/// </summary>
/// <remarks>
/// A broker lock that is already lost when settlement is attempted (another receiver holds the message, or the lease ran out) is not an
/// error the caller can act on: the adapter counts it, logs it and returns normally, and the broker redelivers the message. Any other
/// failure of the broker call is thrown to the caller.
/// </remarks>
public interface IReceivedMessage
{
    /// <summary>Acknowledges the message; it is not redelivered.</summary>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>A task that completes when the broker has recorded it.</returns>
    ValueTask CompleteAsync(CancellationToken ct);

    /// <summary>Returns the message to the broker for redelivery, not before <paramref name="delay"/>.</summary>
    /// <param name="delay">The earliest redelivery, or <see langword="null"/> for as soon as possible.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>A task that completes when the broker has recorded it.</returns>
    ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct);

    /// <summary>Refuses the message; it is not redelivered. The framework has already recorded why.</summary>
    /// <param name="reason">A reason code.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>A task that completes when the broker has recorded it.</returns>
    ValueTask RejectAsync(string reason, CancellationToken ct);

    /// <summary>Extends the message lease. Adapters whose <see cref="TransportCapabilities.LeaseRenewal"/> is false do nothing.</summary>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>A task that completes when the lease is extended.</returns>
    ValueTask RenewLeaseAsync(CancellationToken ct);

    /// <summary>
    /// Settles the message as <paramref name="decision"/> says, including its <see cref="SettlementDecision.Description"/> and
    /// <see cref="SettlementDecision.Properties"/> where the broker can carry them. The default maps the decision to
    /// <see cref="CompleteAsync"/>, <see cref="RetryLaterAsync"/> or <see cref="RejectAsync"/> and drops the description and properties,
    /// which is what an adapter does when its broker has nowhere to put them. An adapter that can carry them overrides this method.
    /// </summary>
    /// <param name="decision">What to do. <see cref="SettlementKind.Deferred"/> is not a settlement and is refused.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>A task that completes when the broker has recorded it.</returns>
    /// <exception cref="ArgumentException">The decision is <see cref="SettlementKind.Deferred"/>.</exception>
    ValueTask SettleAsync(SettlementDecision decision, CancellationToken ct) => decision.Kind switch
    {
        SettlementKind.Complete => CompleteAsync(ct),
        SettlementKind.RetryLater => RetryLaterAsync(decision.Delay, ct),
        SettlementKind.Reject => RejectAsync(decision.Reason ?? "Rejected", ct),
        _ => throw new ArgumentException($"A {decision.Kind} decision does not settle the message; give Complete, RetryLater or Reject.", nameof(decision)),
    };
}

/// <summary>How the broker settles messages.</summary>
public enum SettlementModel
{
    /// <summary>Complete, abandon and reject per message.</summary>
    PerMessage,

    /// <summary>A position commits per partition.</summary>
    Offset,

    /// <summary>No acknowledgement.</summary>
    AtMostOnce,
}

/// <summary>How the broker orders messages.</summary>
public enum OrderingModel
{
    /// <summary>No ordering.</summary>
    None,

    /// <summary>Per partition key.</summary>
    PartitionKey,

    /// <summary>Per message group or session.</summary>
    MessageGroup,

    /// <summary>One active consumer.</summary>
    SingleActiveConsumer,
}

/// <summary>What a broker does natively. The framework fills every gap from the database.</summary>
/// <param name="Settlement">How messages are settled.</param>
/// <param name="Ordering">How messages are ordered.</param>
/// <param name="NativeDeduplication">The broker drops duplicate sends within a window.</param>
/// <param name="DeduplicationWindow">The window, when <paramref name="NativeDeduplication"/> is true.</param>
/// <param name="NativeDelayedDelivery">The broker can hold a message until a time.</param>
/// <param name="MaxDelay">The longest native delay.</param>
/// <param name="NativeDeadLetter">The broker has a dead-letter destination.</param>
/// <param name="LeaseRenewal">A per-message lease can be extended.</param>
/// <param name="MaxMessageBytes">The largest accepted message.</param>
/// <param name="BrokerSideFiltering">Subscriptions can filter by topic.</param>
/// <param name="PerKeyOrderingAcrossConsumers">Per-key order holds with competing consumers.</param>
public sealed record TransportCapabilities(
    SettlementModel Settlement,
    OrderingModel Ordering,
    bool NativeDeduplication,
    TimeSpan? DeduplicationWindow,
    bool NativeDelayedDelivery,
    TimeSpan? MaxDelay,
    bool NativeDeadLetter,
    bool LeaseRenewal,
    int MaxMessageBytes,
    bool BrokerSideFiltering,
    bool PerKeyOrderingAcrossConsumers)
{
    /// <summary>
    /// The most messages one receiver can hold leased and unsettled at once for a subscription, or <see langword="null"/> when the
    /// adapter knows of no limit. A batch subscription holds <see cref="BatchOptions.MaxSize"/> times
    /// <see cref="BatchOptions.MaxConcurrentBatches"/> messages, and the host refuses to start it above this value.
    /// </summary>
    public int? MaxBatchSize { get; init; }
}

/// <summary>Consumption mode of a subscription.</summary>
public enum ConsumerMode
{
    /// <summary>Consumers of one subscription compete for messages.</summary>
    Competing,

    /// <summary>Consumer group.</summary>
    ConsumerGroup,

    /// <summary>Share group.</summary>
    ShareGroup,

    /// <summary>Every live instance receives every message.</summary>
    Broadcast,
}

/// <summary>A logical route to a physical destination.</summary>
public sealed record SenderDescriptor
{
    /// <summary>The logical route name.</summary>
    public required string Route { get; init; }

    /// <summary>The physical destination (queue, topic).</summary>
    public required string Destination { get; init; }

    /// <summary>The topic template, when the route has topics.</summary>
    public string? TopicTemplate { get; init; }

    /// <summary>Whether per-key order matters on this route.</summary>
    public bool Ordered { get; init; }

    /// <summary>Shard count for sharded publishing.</summary>
    public int Shards { get; init; } = 1;

    /// <summary>Adapter-specific settings.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();
}

/// <summary>A subscription to a source.</summary>
public sealed record SubscriptionDescriptor
{
    /// <summary>The subscription name (consumer group, queue consumer).</summary>
    public required string Subscription { get; init; }

    /// <summary>The physical source (queue, topic).</summary>
    public required string Source { get; init; }

    /// <summary>Topic patterns to receive, when the source has topics.</summary>
    public IReadOnlyList<string> TopicPatterns { get; init; } = [];

    /// <summary>Whether per-key order matters.</summary>
    public bool Ordered { get; init; }

    /// <summary>The shard served, when sharded.</summary>
    public int? Shard { get; init; }

    /// <summary>The most messages handled at once. The adapter stops fetching when it is reached.</summary>
    public int MaxInFlight { get; init; } = 1;

    /// <summary>The consumption mode.</summary>
    public ConsumerMode Mode { get; init; } = ConsumerMode.Competing;

    /// <summary>The handler timeout, used to warn when it exceeds the lease.</summary>
    public TimeSpan? HandlerTimeout { get; init; }

    /// <summary>Adapter-specific settings.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();
}

/// <summary>One message to send.</summary>
/// <param name="MessageId">The message ID, unchanged on resend. An opaque string of at most <see cref="EnvelopeFormat.MaxIdLength"/> characters.</param>
/// <param name="Type">The wire name.</param>
/// <param name="Source">The producing service.</param>
/// <param name="Tenant">The tenant.</param>
/// <param name="OrderingKey">The ordering key.</param>
/// <param name="Topic">The resolved topic.</param>
/// <param name="DeliverAt">The native delivery time, for adapters that support it.</param>
/// <param name="ExpiresAt">The absolute expiry.</param>
/// <param name="ContentType">The payload media type.</param>
/// <param name="Headers">Every envelope attribute and propagated header, mapped by the route's <see cref="IWireProfile"/>.</param>
/// <param name="Payload">The payload bytes, sent unchanged.</param>
/// <param name="Subject">The broker's native subject (a Service Bus subject, an AMQP subject), or <see langword="null"/> when the profile sets none. An adapter without a native subject ignores it.</param>
/// <param name="CorrelationId">The broker's native correlation ID, or <see langword="null"/> when the profile sets none. An adapter without one ignores it.</param>
public readonly record struct OutgoingEnvelope(
    string MessageId,
    string Type,
    string Source,
    string? Tenant,
    string? OrderingKey,
    string? Topic,
    DateTimeOffset? DeliverAt,
    DateTimeOffset? ExpiresAt,
    string ContentType,
    IReadOnlyDictionary<string, string> Headers,
    ReadOnlyMemory<byte> Payload,
    string? Subject = null,
    string? CorrelationId = null);

/// <summary>One delivered message. Headers are raw and not yet validated.</summary>
public sealed class IncomingEnvelope
{
    /// <summary>The raw headers.</summary>
    public required IReadOnlyDictionary<string, string> Headers { get; init; }

    /// <summary>The payload bytes, valid until the message is settled.</summary>
    public required ReadOnlyMemory<byte> Payload { get; init; }

    /// <summary>The partition, for partitioned brokers.</summary>
    public string? Partition { get; init; }

    /// <summary>The offset, for ordered logs.</summary>
    public long? Offset { get; init; }

    /// <summary>How many times the broker has delivered this message, starting at 1.</summary>
    public int DeliveryCount { get; init; }

    /// <summary>When the broker accepted the message.</summary>
    public DateTimeOffset? EnqueuedAt { get; init; }

    /// <summary>The broker's native message ID, or <see langword="null"/> when the broker has none or the adapter does not report it. Read by profiles that take identity from native properties.</summary>
    public string? NativeMessageId { get; init; }

    /// <summary>The broker's native correlation ID, or <see langword="null"/>.</summary>
    public string? NativeCorrelationId { get; init; }

    /// <summary>The broker's native subject, or <see langword="null"/>.</summary>
    public string? NativeSubject { get; init; }

    /// <summary>
    /// The routing key or topic the sender published with, or <see langword="null"/> when the broker has none or the adapter does not report it.
    /// Read by profiles that take meaning from the topic, such as the device in <c>devices.pump-7.temperature</c>. It stays the same when the
    /// adapter retries the message.
    /// </summary>
    public string? NativeRoutingKey { get; init; }

    /// <summary>The broker's native content type, or <see langword="null"/>.</summary>
    public string? NativeContentType { get; init; }

    /// <summary>Settles the message when the sink returned <see cref="SettlementDecision.Deferred"/>.</summary>
    public required IReceivedMessage Received { get; init; }

    internal IncomingEnvelope With(int deliveryCount) => Copy(Headers, Payload, deliveryCount);

    internal IncomingEnvelope With(IReadOnlyDictionary<string, string> headers, ReadOnlyMemory<byte> payload) => Copy(headers, payload, DeliveryCount);

    private IncomingEnvelope Copy(IReadOnlyDictionary<string, string> headers, ReadOnlyMemory<byte> payload, int deliveryCount) => new()
    {
        Headers = headers,
        Payload = payload,
        Partition = Partition,
        Offset = Offset,
        DeliveryCount = deliveryCount,
        EnqueuedAt = EnqueuedAt,
        NativeMessageId = NativeMessageId,
        NativeCorrelationId = NativeCorrelationId,
        NativeSubject = NativeSubject,
        NativeRoutingKey = NativeRoutingKey,
        NativeContentType = NativeContentType,
        Received = Received,
    };
}

/// <summary>What happens to a message after the sink handled it.</summary>
public enum SettlementKind
{
    /// <summary>Acknowledge.</summary>
    Complete,

    /// <summary>Redeliver later.</summary>
    RetryLater,

    /// <summary>Refuse.</summary>
    Reject,

    /// <summary>The host settles later through <see cref="IReceivedMessage"/>.</summary>
    Deferred,
}

/// <summary>The sink's instruction for one message.</summary>
/// <param name="Kind">What to do.</param>
/// <param name="Delay">The redelivery delay for <see cref="SettlementKind.RetryLater"/>.</param>
/// <param name="Reason">The reason code for <see cref="SettlementKind.Reject"/>.</param>
/// <param name="Description">
/// Free text that says why, for a person reading the broker's dead-letter record. Never put payload content or secrets in it. A
/// transport that cannot carry it ignores it; the in-memory transport records it, Azure Storage Queues has no place for it.
/// </param>
/// <param name="Properties">Extra name and value pairs for the broker's settlement record, under the same rule as <paramref name="Description"/>.</param>
public readonly record struct SettlementDecision(
    SettlementKind Kind,
    TimeSpan? Delay = null,
    string? Reason = null,
    string? Description = null,
    IReadOnlyDictionary<string, string>? Properties = null)
{
    /// <summary>Acknowledge the message.</summary>
    public static SettlementDecision Complete => new(SettlementKind.Complete);

    /// <summary>The host settles the message later through <see cref="IncomingEnvelope.Received"/>.</summary>
    public static SettlementDecision Deferred => new(SettlementKind.Deferred);

    /// <summary>Redeliver the message, not before <paramref name="delay"/>. This is the abandon of brokers that call it that.</summary>
    /// <param name="delay">The earliest redelivery, or <see langword="null"/>.</param>
    /// <param name="description">Free text for the broker's record, or <see langword="null"/>.</param>
    /// <param name="properties">Extra pairs for the broker's record, or <see langword="null"/>.</param>
    /// <returns>The decision.</returns>
    public static SettlementDecision RetryLater(TimeSpan? delay, string? description = null, IReadOnlyDictionary<string, string>? properties = null) =>
        new(SettlementKind.RetryLater, delay, Description: description, Properties: properties);

    /// <summary>Refuse the message.</summary>
    /// <param name="reason">A reason code.</param>
    /// <param name="description">Free text for the broker's record, or <see langword="null"/>.</param>
    /// <param name="properties">Extra pairs for the broker's record, or <see langword="null"/>.</param>
    /// <returns>The decision.</returns>
    public static SettlementDecision Reject(string reason, string? description = null, IReadOnlyDictionary<string, string>? properties = null) =>
        new(SettlementKind.Reject, Reason: reason, Description: description, Properties: properties);

    /// <summary>Returns this decision with a description and properties, for kinds that have no factory parameter for them (<see cref="Complete"/>).</summary>
    /// <param name="description">Free text for the broker's record, or <see langword="null"/>.</param>
    /// <param name="properties">Extra pairs for the broker's record, or <see langword="null"/>.</param>
    /// <returns>The decision with the details set.</returns>
    public SettlementDecision WithDetails(string? description, IReadOnlyDictionary<string, string>? properties = null) =>
        this with { Description = description, Properties = properties };
}

/// <summary>How a receiver stops.</summary>
/// <param name="Timeout">How long to wait for in-flight messages.</param>
/// <param name="RetryUnfinished">Whether unfinished messages return to the broker for redelivery.</param>
public sealed record DrainOptions(TimeSpan Timeout, bool RetryUnfinished = true);

/// <summary>Thrown by a sender when some envelopes of a batch were not accepted and the adapter knows which.</summary>
public sealed class SendBatchException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="failedIndexes">Indexes in the batch that were not accepted.</param>
    /// <param name="inner">The broker error.</param>
    public SendBatchException(IReadOnlyList<int> failedIndexes, Exception inner)
        : base(inner?.Message, inner)
    {
        ArgumentNullException.ThrowIfNull(failedIndexes);
        FailedIndexes = failedIndexes;
    }

    /// <summary>
    /// Indexes in the batch that were not accepted. All others were. For ordered delivery the indexes are every index from the first
    /// failed one to the end of the batch (see <see cref="ITransportSender.SendBatchAsync"/>); the relay logs an error when they are not.
    /// </summary>
    public IReadOnlyList<int> FailedIndexes { get; }
}
