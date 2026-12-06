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
/// Conformance cases for a transport adapter (design cases CK-T01 to CK-T05). Derive a test class, implement
/// <see cref="CreateTransportAsync"/>, and run it. Timing cases call <see cref="WaitAsync"/>; the default waits in real
/// time, so an adapter backed by a fake clock overrides it to advance that clock.
/// </summary>
/// <remarks>
/// Cases that need to know a settlement was applied send a second message and wait for it, which relies on the adapter
/// honouring <see cref="SubscriptionDescriptor.MaxInFlight"/> of 1. This is a skeleton: the cases listed in the transport
/// design that are not here (ordering, lease renewal, scale-out, outage, hostile ingress) are not yet covered.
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
        var inbox = await StartAsync(_ => SettlementDecision.Complete);
        var header = FullHeader(Guid.CreateVersion7());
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
        var inbox = await StartAsync(_ => SettlementDecision.Complete);
        var ids = Enumerable.Range(0, 50).Select(_ => Guid.CreateVersion7()).ToArray();

        await inbox.Sender.SendBatchAsync(ids.Select(id => Outgoing(FullHeader(id), [1, 2, 3])).ToArray(), guard.Token);

        var received = new List<Guid>();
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
        var inbox = await StartAsync(_ => SettlementDecision.Complete);
        var payload = new byte[size];
        Random.Shared.NextBytes(payload);

        await inbox.Sender.SendBatchAsync(new[] { Outgoing(FullHeader(Guid.CreateVersion7()), payload) }, guard.Token);
        var received = await inbox.NextAsync(guard.Token);

        Assert.Equal(payload, received.Payload.ToArray());
    }

    /// <summary>CK-T04: a completed message is not delivered again.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_T04_complete_is_not_redelivered()
    {
        using var guard = new CancellationTokenSource(Guard);
        var inbox = await StartAsync(_ => SettlementDecision.Complete);
        var first = Guid.CreateVersion7();
        var sentinel = Guid.CreateVersion7();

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
        var first = Guid.CreateVersion7();
        var sentinel = Guid.CreateVersion7();
        var inbox = await StartAsync(env => IdOf(env) == first && env.DeliveryCount == 1
            ? SettlementDecision.RetryLater(retry)
            : SettlementDecision.Complete);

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
        var rejected = Guid.CreateVersion7();
        var sentinel = Guid.CreateVersion7();
        var inbox = await StartAsync(env => IdOf(env) == rejected ? SettlementDecision.Reject("UnknownContract") : SettlementDecision.Complete);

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
        var inbox = await StartAsync(_ => SettlementDecision.Deferred);
        var first = Guid.CreateVersion7();
        var sentinel = Guid.CreateVersion7();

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

    /// <summary>CK-T05: a consumer that fails before settling gets the same message again with a higher delivery count.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_T05_failure_before_settlement_redelivers_with_a_higher_delivery_count()
    {
        using var guard = new CancellationTokenSource(Guard);
        var id = Guid.CreateVersion7();
        var inbox = await StartAsync(env => env.DeliveryCount == 1
            ? throw new InvalidOperationException("consumer crashed before settling")
            : SettlementDecision.Complete);

        await inbox.Sender.SendBatchAsync(new[] { Outgoing(FullHeader(id), [1]) }, guard.Token);
        var first = await inbox.NextAsync(guard.Token);
        var second = await inbox.NextAsync(guard.Token);

        Assert.Equal(id, IdOf(first));
        Assert.Equal(id, IdOf(second));
        Assert.Equal(1, first.DeliveryCount);
        Assert.Equal(2, second.DeliveryCount);
    }

    private async Task<Inbox> StartAsync(Func<IncomingEnvelope, SettlementDecision> decide)
    {
        var destination = "ck-" + Guid.NewGuid().ToString("N");
        var inbox = new Inbox(decide);
        inbox.Sender = await Transport.CreateSenderAsync(new RouteDescriptor { Route = destination, Destination = destination }, CancellationToken.None);
        var receiver = await Transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "ck", Source = destination, MaxInFlight = 1 }, inbox, CancellationToken.None);
        _resources.Add(receiver);
        await receiver.StartAsync(CancellationToken.None);
        return inbox;
    }

    private static Guid IdOf(IncomingEnvelope envelope) =>
        CloudEventsHeaders.TryRead(envelope.Headers, out var header, out _) ? header.Id : Guid.Empty;

    private static EnvelopeHeader FullHeader(Guid id) => new()
    {
        Id = id,
        Source = "/services/orders",
        Contract = new ContractKey("orders.order-placed", 1),
        Time = new DateTimeOffset(2026, 12, 5, 10, 15, 30, 123, TimeSpan.Zero),
        ContentType = "application/octet-stream",
        Subject = "orders.au",
        CorrelationId = Guid.CreateVersion7(),
        CausationId = Guid.CreateVersion7(),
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

        public ISender Sender { get; set; } = null!;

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
