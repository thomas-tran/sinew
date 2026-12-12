using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests;

// SG-03 and SG-04: how an envelope maps to transport headers and back is a replaceable profile, per route, with a default.
public class WireProfileTests
{
    /// <summary>A profile that is deliberately unlike CloudEvents: plain "x-" headers, a native subject and a native correlation ID.</summary>
    private sealed class XHeaderProfile(string name = "x-headers", string? refuse = null) : IWireProfile
    {
        public string Name => name;

        public string? Validate(EnvelopeHeader header, ReadOnlyMemory<byte> payload) => refuse;

        public WireOutput Write(EnvelopeHeader header, ReadOnlyMemory<byte> payload) => new(
            new Dictionary<string, string>
            {
                ["x-id"] = header.Id,
                ["x-type"] = header.Contract.Name,
                ["x-time"] = header.Time.ToString("O", CultureInfo.InvariantCulture),
                ["x-profile"] = name,
            },
            payload,
            Subject: header.Contract.Name,
            CorrelationId: header.CorrelationId);

        public bool TryRead(IncomingEnvelope envelope, [NotNullWhen(true)] out ReceivedWire? received, [NotNullWhen(false)] out string? failure)
        {
            if (!envelope.Headers.TryGetValue("x-id", out var id) || !envelope.Headers.TryGetValue("x-type", out var type))
            {
                received = null;
                failure = "x-id or x-type is missing.";
                return false;
            }

            received = new ReceivedWire(
                new EnvelopeHeader
                {
                    Id = id,
                    Source = "foreign",
                    Contract = new ContractKey(type, 0),
                    Time = DateTimeOffset.Parse(envelope.Headers["x-time"], CultureInfo.InvariantCulture),
                    ContentType = "application/json",
                },
                envelope.Payload);
            failure = null;
            return true;
        }
    }

    private sealed class StubReceived : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }

    private static OrderPlaced Order() => new(Guid.NewGuid(), "SKU-1", 1);

    private static MessageConsumer Consumer(ShopHarness shop, List<OrderPlaced>? handled = null)
    {
        var consumer = new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time,
            new MessageConsumerOptions { Name = "inventory", WireProfile = new XHeaderProfile() }, shop.Meters);
        return handled is null
            ? consumer
            : consumer.Handle<OrderPlaced>((m, _, _) =>
            {
                handled.Add(m);
                return default;
            });
    }

    [Fact]
    public async Task The_relay_writes_with_the_default_profile()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        var id = await shop.StageAsync(Order(), new StageOptions { CorrelationId = "case-1" });
        var relay = shop.CreateRelay(configure: o => o.WireProfiles = new WireProfiles(new XHeaderProfile()));

        await relay.RunOnceAsync(TestContext.Current.CancellationToken);

        var delivered = await sink.NextAsync();
        Assert.Equal(id, delivered.Headers["x-id"]);
        Assert.False(delivered.Headers.ContainsKey("ce_id"));
        Assert.Equal(Contracts.OrderPlacedName, delivered.NativeSubject);
        Assert.Equal("case-1", delivered.NativeCorrelationId);
        Assert.Equal(id, delivered.NativeMessageId);
    }

    [Fact]
    public async Task A_route_profile_overrides_the_default_for_its_destination_only()
    {
        await using var shop = new ShopHarness();
        var orders = await shop.ListenAsync("orders");
        var inventory = await shop.ListenAsync("inventory");
        await shop.StageAsync(Order());
        await shop.StageAsync(new ReserveStock(Guid.NewGuid(), "SKU-1", 1));
        var profiles = new WireProfiles(CloudEventsWireProfile.Instance, new Dictionary<string, IWireProfile> { ["orders"] = new XHeaderProfile("orders-profile") });

        await shop.CreateRelay(configure: o => o.WireProfiles = profiles).RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal("orders-profile", (await orders.NextAsync()).Headers["x-profile"]);
        Assert.True((await inventory.NextAsync()).Headers.ContainsKey("ce_id"));
    }

    [Fact]
    public async Task Without_configuration_the_wire_format_is_cloudevents()
    {
        await using var shop = new ShopHarness();
        var sink = await shop.ListenAsync("orders");
        await shop.StageAsync(Order());

        await shop.CreateRelay().RunOnceAsync(TestContext.Current.CancellationToken);

        var delivered = await sink.NextAsync();
        Assert.True(CloudEventsHeaders.TryRead(delivered.Headers, out _, out var error), error);
    }

    [Fact]
    public async Task Staging_is_refused_when_the_route_profile_cannot_write_the_message()
    {
        await using var shop = new ShopHarness(profiles: new WireProfiles(new XHeaderProfile(refuse: "The partner format has no place for tenants.")));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => shop.StageAsync(Order(), new StageOptions { Tenant = "t1" }));

        Assert.Contains("The partner format has no place for tenants.", ex.Message, StringComparison.Ordinal);
        Assert.Contains("orders", ex.Message, StringComparison.Ordinal);
        var rows = await shop.Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 100, TimeSpan.FromMinutes(1)), CancellationToken.None);
        Assert.Empty(rows);
    }

    [Fact]
    public async Task The_consumer_reads_a_foreign_message_through_its_profile_and_resolves_the_contract_by_name()
    {
        await using var shop = new ShopHarness();
        var handled = new List<OrderPlaced>();
        var consumer = Consumer(shop, handled);
        var serialized = shop.Serializer.Serialize(Order());
        var written = new XHeaderProfile().Write(serialized.Header, serialized.Payload);

        var decision = await consumer.OnMessageAsync(
            new IncomingEnvelope { Headers = written.Headers, Payload = serialized.Payload, DeliveryCount = 1, Received = new StubReceived() },
            TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Single(handled);
    }

    [Fact]
    public async Task The_consumer_rejects_a_message_its_profile_cannot_read_as_an_invalid_envelope()
    {
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop);

        var decision = await consumer.OnMessageAsync(
            new IncomingEnvelope { Headers = new Dictionary<string, string>(), Payload = default, DeliveryCount = 1, Received = new StubReceived() },
            TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Reject, decision.Kind);
        Assert.Equal(RejectReason.InvalidEnvelope, decision.Reason);
    }

    [Fact]
    public void The_cloudevents_profile_writes_and_reads_what_CloudEventsHeaders_does()
    {
        var header = Samples.FullHeader();
        var profile = CloudEventsWireProfile.Instance;

        var written = profile.Write(header, new byte[] { 1 });
        var ok = profile.TryRead(new IncomingEnvelope { Headers = written.Headers, Payload = written.Payload, Received = new StubReceived() }, out var received, out var error);

        Assert.True(ok, error);
        Assert.Equal(header, received!.Header);
        Assert.Equal(CloudEventsHeaders.Write(header), written.Headers);
        Assert.Null(profile.Validate(header, new byte[] { 1 }));
    }

    [Fact]
    public async Task Staging_a_message_with_a_header_that_collides_with_an_envelope_attribute_is_refused_and_stores_nothing()
    {
        await using var shop = new ShopHarness();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await shop.StageAsync(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1), new StageOptions { Headers = new Dictionary<string, string> { ["ce_id"] = "forged" } }));

        Assert.Contains("ce_id", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, (await shop.CreateRelay().RunOnceAsync(TestContext.Current.CancellationToken)).Sent);
    }

    [Fact]
    public void A_route_without_a_profile_uses_the_default()
    {
        var profiles = new WireProfiles(CloudEventsWireProfile.Instance, new Dictionary<string, IWireProfile> { ["orders"] = new XHeaderProfile() });

        Assert.Equal("x-headers", profiles.For("orders").Name);
        Assert.Same(CloudEventsWireProfile.Instance, profiles.For("inventory"));
    }
}
