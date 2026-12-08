using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.Interop.Tests;

// ===========================================================================================================================
// SYNTHETIC FIXTURES. Every message in this file was invented for these tests, from the shape the adoption brief describes
// (plain application properties, the message type in a property, an operation in the broker subject, mixed-case partner names).
// None was recorded from a real system. A passing run shows the profile does what its options say; it does not show that a real
// partner's recordings read or write correctly. Replace these fixtures with recordings before relying on the result.
// ===========================================================================================================================

/// <summary>Outbound. This service owns the name.</summary>
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced([property: BusinessKey("OrderNumber")] string OrderNumber, string Sku, int Quantity);

/// <summary>Outbound.</summary>
[Message("orders.order-cancelled", Version = 1)]
public sealed record OrderCancelled([property: BusinessKey("OrderNumber")] string OrderNumber);

/// <summary>Inbound only: a partner fulfilment system owns the mixed-case name.</summary>
[Message("Fulfilment.ShipmentDispatched", Version = 1)]
public sealed record ShipmentDispatched(string OrderNumber, string Carrier);

/// <summary>Outbound, no content.</summary>
[Message("orders.nudge-requested", Version = 1)]
public sealed record NudgeRequested;

/// <summary>Inbound only, no content.</summary>
[Message("Fulfilment.Ping", Version = 1)]
public sealed record FulfilmentPing;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(OrderCancelled))]
[JsonSerializable(typeof(ShipmentDispatched))]
internal sealed partial class InteropJsonContext : JsonSerializerContext
{
}

/// <summary>A codec for a message with no content: it writes zero bytes and accepts zero bytes.</summary>
internal sealed class EmptyCodec<T> : IContractCodec<T>
    where T : notnull, new()
{
    public string ContentType => "application/json";

    public void Encode(T message, IBufferWriter<byte> output)
    {
    }

    public T Decode(ReadOnlySequence<byte> payload) =>
        payload.IsEmpty ? new T() : throw new InvalidOperationException("This message has no content.");
}

public sealed class InteropAcceptanceTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(Start);
    private readonly InMemoryMessageStore _store;
    private readonly InMemoryTransport _broker;
    private readonly List<IAsyncDisposable> _receivers = [];

    public InteropAcceptanceTests()
    {
        _store = new InMemoryMessageStore(_time);
        _broker = new InMemoryTransport("memory", _time);
    }

    private sealed class Sink : IMessageSink, IDisposable
    {
        private readonly ConcurrentQueue<IncomingEnvelope> _all = new();
        private readonly SemaphoreSlim _arrived = new(0);

        public IReadOnlyList<IncomingEnvelope> Deliveries => _all.ToArray();

        public void Dispose() => _arrived.Dispose();

        public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            _all.Enqueue(envelope);
            _arrived.Release();
            return new ValueTask<SettlementDecision>(SettlementDecision.Complete);
        }

        public async Task WaitAsync(int count)
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            for (var i = 0; i < count; i++)
            {
                await _arrived.WaitAsync(guard.Token);
            }
        }
    }

    private sealed class Settled : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }

    internal static PlainPropertiesProfile Profile(TimeProvider time, bool emptyBodyAsObject = false)
    {
        var options = new PlainPropertiesOptions { ProducerName = "shop-orders", EmptyBodyAsObject = emptyBodyAsObject };
        options.BusinessKeyProperties.Add("OrderNumber");
        return new PlainPropertiesProfile(options, time);
    }

    internal static ContractRegistry Contracts() => new ContractRegistryBuilder()
        .Add("orders.order-placed", 1, InteropJsonContext.Default.OrderPlaced, destination: "orders")
        .Add("orders.order-cancelled", 1, InteropJsonContext.Default.OrderCancelled, destination: "orders")
        .Add("orders.nudge-requested", 1, new EmptyCodec<NudgeRequested>(), destination: "orders")
        .Add("Fulfilment.ShipmentDispatched", 1, InteropJsonContext.Default.ShipmentDispatched, destination: "fulfilment", inboundOnly: true)
        .Add("Fulfilment.Ping", 1, new EmptyCodec<FulfilmentPing>(), destination: "fulfilment", inboundOnly: true)
        .Build();

    private (MessageSerializer Serializer, MessageStager Stager, WireProfiles Profiles) Parts(bool emptyBodyAsObject = false)
    {
        var profiles = new WireProfiles(Profile(_time, emptyBodyAsObject));
        var serializer = new MessageSerializer(Contracts(), _time, new MessageSerializerOptions { ServiceName = "orders" });
        return (serializer, new MessageStager(serializer, new MessageStagerOptions { WireProfiles = profiles }), profiles);
    }

    private async Task<Sink> ListenAsync(string destination)
    {
        var sink = new Sink();
        var receiver = await _broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "test-" + destination, Source = destination, MaxInFlight = 1 }, sink, CancellationToken.None);
        _receivers.Add(receiver);
        await receiver.StartAsync(CancellationToken.None);
        return sink;
    }

    private async Task StageAsync<T>(MessageStager stager, T message, StageOptions? options = null)
        where T : notnull
    {
        await using var tx = await _store.BeginTransactionAsync(CancellationToken.None);
        await stager.StageAsync(tx, message, options, CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
    }

    private OutboxRelay Relay(WireProfiles profiles) =>
        new(_store, _broker, _time, new RelayOptions { Instance = "relay-a", WireProfiles = profiles });

    private MessageConsumer Consumer(MessageSerializer serializer, MessageStager stager, bool emptyBodyAsObject = false) =>
        new(_store, serializer, stager, _time,
            new MessageConsumerOptions { Name = "orders-service", WireProfile = Profile(_time, emptyBodyAsObject) });

    private static IncomingEnvelope Partner(Dictionary<string, string> properties, string body, string? subject = null) => new()
    {
        Headers = properties,
        Payload = Encoding.UTF8.GetBytes(body),
        NativeSubject = subject,
        NativeContentType = "application/json",
        DeliveryCount = 1,
        Received = new Settled(),
    };

    private static Dictionary<string, string> PartnerShipment() => new()
    {
        ["MessageId"] = "FUL-2026-77",
        ["CorrelationId"] = "case-4711/2026",
        ["MessageType"] = "Fulfilment.ShipmentDispatched",
        ["ContractVersion"] = "1",
        ["Timestamp"] = "2026-12-05T11:30:00.000Z",
        ["Producer"] = "fulfilment-erp",
        ["OrderNumber"] = "SO-1001",
    };

    [Fact]
    public async Task Golden_outbound_message_carries_exactly_the_agreed_properties_and_native_fields()
    {
        var (serializer, stager, profiles) = Parts();
        var sink = await ListenAsync("orders");
        await StageAsync(stager, new OrderPlaced("SO-1001", "SKU-1", 2), new StageOptions { MessageId = "SO-1001/placed", CorrelationId = "case-4711/2026" });

        await Relay(profiles).RunOnceAsync(TestContext.Current.CancellationToken);
        await sink.WaitAsync(1);

        var delivered = Assert.Single(sink.Deliveries);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["MessageId"] = "SO-1001/placed",
                ["CorrelationId"] = "case-4711/2026",
                ["MessageType"] = "orders.order-placed",
                ["ContractVersion"] = "1",
                ["Timestamp"] = "2026-12-05T10:00:00.000Z",
                ["Producer"] = "shop-orders",
                ["OrderNumber"] = "SO-1001",
            },
            delivered.Headers.Where(h => h.Key != "traceparent").ToDictionary(h => h.Key, h => h.Value));
        Assert.Equal("orders.order-placed", delivered.NativeSubject);
        Assert.Equal("case-4711/2026", delivered.NativeCorrelationId);
        Assert.Equal("SO-1001/placed", delivered.NativeMessageId);
        Assert.Equal("application/json", delivered.NativeContentType);
        Assert.Equal("{\"orderNumber\":\"SO-1001\",\"sku\":\"SKU-1\",\"quantity\":2}", Encoding.UTF8.GetString(delivered.Payload.Span));
        Assert.DoesNotContain(delivered.Headers.Keys, k => k.StartsWith("ce_", StringComparison.Ordinal));
        Assert.NotNull(serializer);
    }

    [Fact]
    public async Task Golden_inbound_message_reaches_the_handler_with_its_business_key_and_correlation()
    {
        var (serializer, stager, _) = Parts();
        ShipmentDispatched? handled = null;
        ConsumeContext? seen = null;
        var consumer = Consumer(serializer, stager).Handle<ShipmentDispatched>((message, context, _) =>
        {
            handled = message;
            seen = context;
            return default;
        });

        var decision = await consumer.OnMessageAsync(
            Partner(PartnerShipment(), "{\"orderNumber\":\"SO-1001\",\"carrier\":\"DHL\"}", subject: "Fulfilment.ShipmentDispatched"),
            TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(new ShipmentDispatched("SO-1001", "DHL"), handled);
        Assert.Equal(new BusinessKey("OrderNumber", "SO-1001"), seen!.BusinessKey);
        Assert.Equal("FUL-2026-77", seen.Header.Id);
        Assert.Equal("case-4711/2026", seen.Header.CorrelationId);
        Assert.Equal("fulfilment-erp", seen.Header.Source);
        Assert.Equal("orders-service:FUL-2026-77", seen.IdempotencyKey);
    }

    [Fact]
    public async Task A_message_type_that_is_not_registered_is_rejected_by_the_allowlist()
    {
        var (serializer, stager, _) = Parts();
        var consumer = Consumer(serializer, stager).Handle<ShipmentDispatched>((_, _, _) => default);
        var properties = PartnerShipment();
        properties["MessageType"] = "Fulfilment.SomethingNew";

        var decision = await consumer.OnMessageAsync(Partner(properties, "{}", "Fulfilment.SomethingNew"), TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Equal(RejectReason.UnknownContract, decision.Reason);
    }

    [Fact]
    public async Task Disagreeing_type_sources_are_rejected_as_an_invalid_envelope()
    {
        var (serializer, stager, _) = Parts();
        var handlerRan = false;
        var consumer = Consumer(serializer, stager).Handle<ShipmentDispatched>((_, _, _) =>
        {
            handlerRan = true;
            return default;
        });

        var decision = await consumer.OnMessageAsync(
            Partner(PartnerShipment(), "{\"orderNumber\":\"SO-1001\",\"carrier\":\"DHL\"}", subject: "Fulfilment.Ping"),
            TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Equal(RejectReason.InvalidEnvelope, decision.Reason);
        Assert.False(handlerRan);
    }

    [Fact]
    public async Task Filter_routing_on_the_message_type_property_selects_the_right_messages()
    {
        // The broker's subscription filter is not exercised here: the in-memory transport has no filters. This evaluates the same
        // predicate a broker rule would (MessageType = 'orders.order-placed') over the properties the profile wrote, which shows the
        // property a filter needs is present, under the configured name, with the exact value.
        var (_, stager, profiles) = Parts();
        var sink = await ListenAsync("orders");
        await StageAsync(stager, new OrderPlaced("SO-1", "SKU-1", 1));
        await StageAsync(stager, new OrderCancelled("SO-2"));
        await StageAsync(stager, new OrderPlaced("SO-3", "SKU-2", 1));

        await Relay(profiles).RunOnceAsync(TestContext.Current.CancellationToken);
        await sink.WaitAsync(3);

        var matched = sink.Deliveries.Where(d => d.Headers.TryGetValue("MessageType", out var type) && type == "orders.order-placed").ToArray();
        Assert.Equal(2, matched.Length);
        Assert.All(matched, d => Assert.Equal("orders.order-placed", d.NativeSubject));
        Assert.Single(sink.Deliveries, d => d.Headers["MessageType"] == "orders.order-cancelled");
    }

    [Fact]
    public async Task An_empty_body_is_written_as_an_empty_object_and_read_back_as_no_payload()
    {
        var (serializer, stager, profiles) = Parts(emptyBodyAsObject: true);
        var sink = await ListenAsync("orders");
        await StageAsync(stager, new NudgeRequested());

        await Relay(profiles).RunOnceAsync(TestContext.Current.CancellationToken);
        await sink.WaitAsync(1);

        Assert.Equal("{}", Encoding.UTF8.GetString(Assert.Single(sink.Deliveries).Payload.Span));

        var pings = 0;
        var consumer = Consumer(serializer, stager, emptyBodyAsObject: true).Handle<FulfilmentPing>((_, _, _) =>
        {
            pings++;
            return default;
        });
        var properties = new Dictionary<string, string> { ["MessageId"] = "PING-1", ["MessageType"] = "Fulfilment.Ping" };

        var decision = await consumer.OnMessageAsync(Partner(properties, "{}"), TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(1, pings);
    }

    [Fact]
    public async Task A_sinew_message_round_trips_through_the_plain_profile_on_both_sides()
    {
        var (serializer, stager, profiles) = Parts();
        var handled = new List<OrderPlaced>();
        ConsumeContext? seen = null;
        var consumer = Consumer(serializer, stager).Handle<OrderPlaced>((message, context, _) =>
        {
            handled.Add(message);
            seen = context;
            return default;
        });
        var sink = await ListenAsync("orders");
        await StageAsync(stager, new OrderPlaced("SO-9", "SKU-9", 3), new StageOptions { MessageId = "SO-9/placed" });
        await Relay(profiles).RunOnceAsync(TestContext.Current.CancellationToken);
        await sink.WaitAsync(1);

        var decision = await consumer.OnMessageAsync(Assert.Single(sink.Deliveries), TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Equal(new OrderPlaced("SO-9", "SKU-9", 3), Assert.Single(handled));
        Assert.Equal(new BusinessKey("OrderNumber", "SO-9"), seen!.BusinessKey);
    }

    [Fact]
    public async Task Staging_a_message_the_profile_cannot_send_is_refused_before_it_reaches_the_outbox()
    {
        var (_, stager, _) = Parts();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StageAsync(stager, new OrderPlaced("SO-1", "SKU-1", 1), new StageOptions { Tenant = "seller-42" }));

        Assert.Contains("TenantProperty", ex.Message, StringComparison.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var receiver in _receivers)
        {
            await receiver.DisposeAsync();
        }

        await _broker.DisposeAsync();
    }
}
