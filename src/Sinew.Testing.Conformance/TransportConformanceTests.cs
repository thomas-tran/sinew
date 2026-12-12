using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Testing.Conformance;

/// <summary>
/// Conformance cases for a transport adapter (design cases CK-T01 to CK-T06). Derive a test class, implement
/// <see cref="CreateTransportAsync"/>, and run it. Timing cases call <see cref="WaitAsync"/>; the default waits in real
/// time, so an adapter backed by a fake clock overrides it to advance that clock.
/// </summary>
/// <remarks>
/// Cases that need to know a settlement was applied send a second message and wait for it, which relies on the adapter
/// honouring <see cref="SubscriptionDescriptor.MaxInFlight"/> of 1. This is a skeleton: the cases listed in the transport
/// design that are not here (ordering under failure, lease renewal, scale-out, outage, hostile ingress) are not yet covered.
/// </remarks>
public abstract class TransportConformanceTests : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private readonly List<IAsyncDisposable> _resources = [];
    private ITransport? _transport;

    /// <summary>The transport under test, created fresh for every case.</summary>
    protected ITransport Transport => _transport ?? throw new InvalidOperationException("The transport is created in InitializeAsync.");

    /// <summary>Delay used by the retry case. Real-broker adapters keep it short; fake-clock adapters ignore its magnitude.</summary>
    protected virtual TimeSpan RetryDelay => TimeSpan.FromSeconds(2);

    /// <summary>Creates the adapter under test.</summary>
    /// <param name="ct">Cancels creation.</param>
    /// <returns>The transport.</returns>
    protected abstract ValueTask<ITransport> CreateTransportAsync(CancellationToken ct);

    /// <summary>Lets <paramref name="delay"/> pass. Override to advance a fake clock.</summary>
    /// <param name="delay">The time to pass.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>A task that completes when the time has passed.</returns>
    protected virtual ValueTask WaitAsync(TimeSpan delay, CancellationToken ct) => new(Task.Delay(delay, ct));

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        _transport = await CreateTransportAsync(CancellationToken.None);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (var resource in _resources)
        {
            await resource.DisposeAsync();
        }

        if (_transport is not null)
        {
            await _transport.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>CK-T01: every attribute, extension and the payload bytes arrive unchanged.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_T01_envelope_round_trip_keeps_attributes_and_payload_bytes()
    {
        using var guard = new CancellationTokenSource(Guard);
        var inbox = await StartAsync(_ => SettlementDecision.Complete, guard.Token);
        var header = FullHeader(NewId());
        var payload = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();

        await inbox.Sender.SendBatchAsync(new[] { Outgoing(header, payload) }, guard.Token);
        var received = await inbox.NextAsync(guard.Token);

        Assert.True(CloudEventsHeaders.TryRead(received.Headers, out var parsed, out var error), error);
        Assert.Equal(header, parsed);
        Assert.Equal(payload, received.Payload.ToArray());
        Assert.Equal(1, received.DeliveryCount);
    }

    /// <summary>CK-T02: a batch is accepted whole and delivered, in broker order for one in-flight message.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_T02_batch_send_delivers_every_message_in_order()
    {
        using var guard = new CancellationTokenSource(Guard);
        var inbox = await StartAsync(_ => SettlementDecision.Complete, guard.Token);
        var ids = Enumerable.Range(0, 50).Select(_ => NewId()).ToArray();

        await inbox.Sender.SendBatchAsync(ids.Select(id => Outgoing(FullHeader(id), [1, 2, 3])).ToArray(), guard.Token);

        var received = new List<string>();
        for (var i = 0; i < ids.Length; i++)
        {
            received.Add(IdOf(await inbox.NextAsync(guard.Token)));
        }

        Assert.Equal(ids, received);
    }

    /// <summary>CK-T03: a message at the largest size the transport declares, less the header reserve, is accepted.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_T03_message_at_the_declared_size_limit_is_delivered()
    {
        const int headerReserve = 16 * 1024;
        var size = Math.Min(Transport.Capabilities.MaxMessageBytes, 8 * 1024 * 1024) - headerReserve;
        Assert.True(size > 0, "MaxMessageBytes must leave room for the 16 KiB header reserve.");
        using var guard = new CancellationTokenSource(Guard);
        var inbox = await StartAsync(_ => SettlementDecision.Complete, guard.Token);
        var payload = new byte[size];
        new Random(3).NextBytes(payload);

        await inbox.Sender.SendBatchAsync(new[] { Outgoing(FullHeader(NewId()), payload) }, guard.Token);
        var received = await inbox.NextAsync(guard.Token);

        Assert.Equal(payload, received.Payload.ToArray());
    }

    /// <summary>CK-T04: a completed message is not delivered again.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_T04_complete_is_not_redelivered()
    {
        using var guard = new CancellationTokenSource(Guard);
        var inbox = await StartAsync(_ => SettlementDecision.Complete, guard.Token);
        var first = NewId();
        var sentinel = NewId();

        await inbox.Sender.SendBatchAsync(new[] { Outgoing(FullHeader(first), [1]), Outgoing(FullHeader(sentinel), [2]) }, guard.Token);
        await inbox.NextAsync(guard.Token);
        await inbox.NextAsync(guard.Token);
        await WaitAsync(RetryDelay, guard.Token);

        Assert.Equal(2, inbox.Deliveries.Length);
        Assert.Equal(1, inbox.Deliveries.Count(d => IdOf(d) == first));
    }

    /// <summary>CK-T04: a message that asked to retry is not delivered before the delay, then arrives with a higher delivery count.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_T04_retry_later_is_not_redelivered_before_the_delay()
    {
        using var guard = new CancellationTokenSource(Guard);
        var retry = RetryDelay;
        var first = NewId();
        var sentinel = NewId();
        var inbox = await StartAsync(env => IdOf(env) == first && env.DeliveryCount == 1
            ? SettlementDecision.RetryLater(retry)
            : SettlementDecision.Complete, guard.Token);

        await inbox.Sender.SendBatchAsync(new[] { Outgoing(FullHeader(first), [1]), Outgoing(FullHeader(sentinel), [2]) }, guard.Token);
        await inbox.NextAsync(guard.Token); // first, attempt 1
        await inbox.NextAsync(guard.Token); // sentinel: the retry decision has been applied once this arrives
        await WaitAsync(retry / 2, guard.Token);
        Assert.False(inbox.TryPeek(), "The message was redelivered before the retry delay passed.");

        await WaitAsync(retry, guard.Token);
        var again = await inbox.NextAsync(guard.Token);

        Assert.Equal(first, IdOf(again));
        Assert.Equal(2, again.DeliveryCount);
    }

    /// <summary>CK-T04: a rejected message is not delivered again.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_T04_reject_is_not_redelivered()
    {
        using var guard = new CancellationTokenSource(Guard);
        var rejected = NewId();
        var sentinel = NewId();
        var inbox = await StartAsync(env => IdOf(env) == rejected ? SettlementDecision.Reject("UnknownContract") : SettlementDecision.Complete, guard.Token);

        await inbox.Sender.SendBatchAsync(new[] { Outgoing(FullHeader(rejected), [1]), Outgoing(FullHeader(sentinel), [2]) }, guard.Token);
        await inbox.NextAsync(guard.Token);
        await inbox.NextAsync(guard.Token);
        await WaitAsync(RetryDelay, guard.Token);

        Assert.Equal(1, inbox.Deliveries.Count(d => IdOf(d) == rejected));
    }

    /// <summary>CK-T04: a deferred message is settled later through its received handle.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_T04_deferred_message_is_settled_by_the_host_later()
    {
        using var guard = new CancellationTokenSource(Guard);
        var inbox = await StartAsync(_ => SettlementDecision.Deferred, guard.Token);
        var first = NewId();
        var sentinel = NewId();

        await inbox.Sender.SendBatchAsync(new[] { Outgoing(FullHeader(first), [1]), Outgoing(FullHeader(sentinel), [2]) }, guard.Token);
        var held = await inbox.NextAsync(guard.Token);
        await held.Received.CompleteAsync(guard.Token);
        var next = await inbox.NextAsync(guard.Token);
        await next.Received.CompleteAsync(guard.Token);
        await WaitAsync(RetryDelay, guard.Token);

        Assert.Equal(first, IdOf(held));
        Assert.Equal(sentinel, IdOf(next));
        Assert.Equal(2, inbox.Deliveries.Length);
    }

    /// <summary>
    /// CK-T04: a decision that carries a description and properties settles exactly as the same decision without them. An adapter that cannot
    /// carry the details drops them; it never fails, redelivers a completed or rejected message, or delivers a retry early.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_T04_settlement_details_do_not_change_the_outcome()
    {
        using var guard = new CancellationTokenSource(Guard);
        var details = new Dictionary<string, string> { ["case"] = "ck" };
        var completed = NewId();
        var rejected = NewId();
        var retried = NewId();
        var sentinel = NewId();
        var inbox = await StartAsync(env =>
        {
            var id = IdOf(env);
            if (id == completed)
            {
                return SettlementDecision.Complete.WithDetails("done", details);
            }

            if (id == rejected)
            {
                return SettlementDecision.Reject("UnknownContract", "no handler", details);
            }

            return id == retried && env.DeliveryCount == 1
                ? SettlementDecision.RetryLater(RetryDelay, "try again", details)
                : SettlementDecision.Complete;
        }, guard.Token);

        await inbox.Sender.SendBatchAsync(
            new[] { Outgoing(FullHeader(completed), [1]), Outgoing(FullHeader(rejected), [2]), Outgoing(FullHeader(retried), [3]), Outgoing(FullHeader(sentinel), [4]) }, guard.Token);
        for (var i = 0; i < 4; i++)
        {
            await inbox.NextAsync(guard.Token);
        }

        await WaitAsync(RetryDelay * 2, guard.Token);
        var again = await inbox.NextAsync(guard.Token);

        Assert.Equal(retried, IdOf(again));
        Assert.Equal(2, again.DeliveryCount);
        Assert.Equal(1, inbox.Deliveries.Count(d => IdOf(d) == completed));
        Assert.Equal(1, inbox.Deliveries.Count(d => IdOf(d) == rejected));
    }

    /// <summary>CK-T04: a deferred message can be settled by the host with a decision that carries details.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_T04_host_settlement_with_details_settles_the_message()
    {
        using var guard = new CancellationTokenSource(Guard);
        var inbox = await StartAsync(_ => SettlementDecision.Deferred, guard.Token);
        var first = NewId();
        var sentinel = NewId();

        await inbox.Sender.SendBatchAsync(new[] { Outgoing(FullHeader(first), [1]), Outgoing(FullHeader(sentinel), [2]) }, guard.Token);
        var held = await inbox.NextAsync(guard.Token);
        await held.Received.SettleAsync(SettlementDecision.Reject("Late", "settled by the host", new Dictionary<string, string> { ["k"] = "v" }), guard.Token);
        var next = await inbox.NextAsync(guard.Token);
        await next.Received.CompleteAsync(guard.Token);
        await WaitAsync(RetryDelay, guard.Token);

        Assert.Equal(first, IdOf(held));
        Assert.Equal(sentinel, IdOf(next));
        Assert.Equal(2, inbox.Deliveries.Length);
    }

    /// <summary>CK-T05: a consumer that fails before settling gets the same message again with a higher delivery count.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_T05_failure_before_settlement_redelivers_with_a_higher_delivery_count()
    {
        using var guard = new CancellationTokenSource(Guard);
        var id = NewId();
        var inbox = await StartAsync(env => env.DeliveryCount == 1
            ? throw new InvalidOperationException("consumer crashed before settling")
            : SettlementDecision.Complete, guard.Token);

        await inbox.Sender.SendBatchAsync(new[] { Outgoing(FullHeader(id), [1]) }, guard.Token);
        var first = await inbox.NextAsync(guard.Token);
        var second = await inbox.NextAsync(guard.Token);

        Assert.Equal(id, IdOf(first));
        Assert.Equal(id, IdOf(second));
        Assert.Equal(1, first.DeliveryCount);
        Assert.Equal(2, second.DeliveryCount);
    }

    /// <summary>
    /// CK-T06: an ordered subscription is either refused with <see cref="NotSupportedException"/> (the transport declares
    /// <see cref="OrderingModel.None"/>) or delivers messages to the sink in the order they were sent, even with several in flight.
    /// A transport that accepts <see cref="SubscriptionDescriptor.Ordered"/> but reorders fails here; one that cannot order must refuse at startup.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_T06_ordered_subscription_is_refused_or_delivers_in_send_order()
    {
        using var guard = new CancellationTokenSource(Guard);
        var destination = "ck-" + Guid.NewGuid().ToString("N");
        var inbox = new Inbox(_ => SettlementDecision.Complete);
        var descriptor = new SubscriptionDescriptor { Subscription = "ck", Source = destination, MaxInFlight = 4, Ordered = true };

        // A transport that cannot order may refuse on either side, so both creations are inside the guard.
        ITransportSender sender;
        IReceiver receiver;
        try
        {
            sender = await Transport.CreateSenderAsync(new SenderDescriptor { Route = destination, Destination = destination, Ordered = true }, guard.Token);
            inbox.Sender = sender;
            receiver = await Transport.CreateReceiverAsync(descriptor, inbox, guard.Token);
        }
        catch (NotSupportedException)
        {
            Assert.Equal(OrderingModel.None, Transport.Capabilities.Ordering);
            return;
        }

        _resources.Add(receiver);
        Assert.NotEqual(OrderingModel.None, Transport.Capabilities.Ordering);
        await receiver.StartAsync(guard.Token);
        var ids = Enumerable.Range(0, 40).Select(_ => NewId()).ToArray();
        await sender.SendBatchAsync(ids.Select(id => Outgoing(FullHeader(id), [1])).ToArray(), guard.Token);

        var received = new List<string>();
        for (var i = 0; i < ids.Length; i++)
        {
            received.Add(IdOf(await inbox.NextAsync(guard.Token)));
        }

        Assert.Equal(ids, received);
    }

    private async Task<Inbox> StartAsync(Func<IncomingEnvelope, SettlementDecision> decide, CancellationToken ct)
    {
        var destination = "ck-" + Guid.NewGuid().ToString("N");
        var inbox = new Inbox(decide);
        inbox.Sender = await Transport.CreateSenderAsync(new SenderDescriptor { Route = destination, Destination = destination }, ct);
        var receiver = await Transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "ck", Source = destination, MaxInFlight = 1 }, inbox, ct);
        _resources.Add(receiver);
        await receiver.StartAsync(ct);
        return inbox;
    }

    private static string NewId() => Guid.CreateVersion7().ToString("D");

    private static string IdOf(IncomingEnvelope envelope) =>
        CloudEventsHeaders.TryRead(envelope.Headers, out var header, out _) ? header.Id : string.Empty;

    private static EnvelopeHeader FullHeader(string id) => new()
    {
        Id = id,
        Source = "/services/orders",
        Contract = new ContractKey("orders.order-placed", 1),
        Time = new DateTimeOffset(2026, 12, 5, 10, 15, 30, 123, TimeSpan.Zero),
        ContentType = "application/octet-stream",
        Subject = "orders.au",
        CorrelationId = NewId(),
        CausationId = NewId(),
        Tenant = "seller-42",
        OrderingKey = "order-1",
        ExpiresAt = new DateTimeOffset(2026, 12, 5, 10, 20, 30, TimeSpan.Zero),
        OriginSubject = "c-8a1f",
        Headers = new Dictionary<string, string> { ["x-channel"] = "web" },
    };

    private static OutgoingEnvelope Outgoing(EnvelopeHeader header, byte[] payload) => new(
        header.Id, header.Contract.Name, header.Source, header.Tenant, header.OrderingKey, header.Subject, null, header.ExpiresAt,
        header.ContentType, CloudEventsHeaders.Write(header), payload);

    private sealed class Inbox(Func<IncomingEnvelope, SettlementDecision> decide) : IMessageSink
    {
        private readonly Channel<IncomingEnvelope> _channel = Channel.CreateUnbounded<IncomingEnvelope>();
        private readonly List<IncomingEnvelope> _deliveries = [];

        public ITransportSender Sender { get; set; } = null!;

        public IncomingEnvelope[] Deliveries
        {
            get
            {
                lock (_deliveries)
                {
                    return _deliveries.ToArray();
                }
            }
        }

        public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            lock (_deliveries)
            {
                _deliveries.Add(envelope);
            }

            // The test sees the delivery first; a decision that throws then models a consumer that failed before settling.
            _channel.Writer.TryWrite(envelope);
            return new ValueTask<SettlementDecision>(decide(envelope));
        }

        public async Task<IncomingEnvelope> NextAsync(CancellationToken ct) => await _channel.Reader.ReadAsync(ct);

        public bool TryPeek() => _channel.Reader.TryPeek(out _);
    }
}
