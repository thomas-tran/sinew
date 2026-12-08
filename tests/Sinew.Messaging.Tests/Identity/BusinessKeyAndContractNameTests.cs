using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests;

[Message("orders.invoice-issued", Version = 1)]
public sealed record InvoiceIssued([property: BusinessKey("InvoiceNumber")] string Number, decimal Total);

[Message("orders.invoice-posted", Version = 1)]
public sealed record InvoicePosted(string Number);

[Message("orders.double-keyed", Version = 1)]
public sealed record DoubleKeyed([property: BusinessKey] string A, [property: BusinessKey] string B);

[Message("PARTNER.Invoice.Paid", Version = 1)]
public sealed record PartnerInvoicePaid(string Number);

[JsonSerializable(typeof(InvoiceIssued))]
[JsonSerializable(typeof(InvoicePosted))]
[JsonSerializable(typeof(DoubleKeyed))]
[JsonSerializable(typeof(PartnerInvoicePaid))]
internal sealed partial class InvoiceJsonContext : JsonSerializerContext
{
}

// The business key: a name and value the business knows a case by, carried from a handled message to what its handler stages.
public class BusinessKeyAndContractNameTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));

    private static ContractRegistry Registry() => new ContractRegistryBuilder()
        .Add("orders.invoice-issued", 1, InvoiceJsonContext.Default.InvoiceIssued, destination: "billing")
        .Add("orders.invoice-posted", 1, InvoiceJsonContext.Default.InvoicePosted, destination: "ledger")
        .Build();

    private MessageSerializer Serializer() => new(Registry(), _time, new MessageSerializerOptions { ServiceName = "billing" });

    [Fact]
    public void A_property_marked_with_BusinessKey_supplies_the_key_under_the_attribute_name()
    {
        var message = Serializer().Serialize(new InvoiceIssued("INV-2026-0042", 10m));

        Assert.Equal(new BusinessKey("InvoiceNumber", "INV-2026-0042"), message.Header.BusinessKey);
    }

    [Fact]
    public void A_stage_option_overrides_the_marked_property()
    {
        var message = Serializer().Serialize(new InvoiceIssued("INV-1", 10m), new StageOptions { BusinessKey = new BusinessKey("Case", "C-9") });

        Assert.Equal(new BusinessKey("Case", "C-9"), message.Header.BusinessKey);
    }

    [Fact]
    public void A_message_without_a_key_carries_none()
    {
        Assert.Null(Serializer().Serialize(new InvoicePosted("INV-1")).Header.BusinessKey);
    }

    [Fact]
    public void An_empty_marked_value_means_no_key_and_is_not_refused()
    {
        Assert.Null(Serializer().Serialize(new InvoiceIssued(string.Empty, 1m)).Header.BusinessKey);
    }

    [Fact]
    public void A_key_value_over_the_id_limit_is_refused_and_the_message_names_the_limit()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            Serializer().Serialize(new InvoiceIssued(new string('x', 129), 1m)));

        Assert.Contains("128", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("xxxxxxxx", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_marked_properties_fail_at_registration()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            new ContractRegistryBuilder().Add("orders.double-keyed", 1, InvoiceJsonContext.Default.DoubleKeyed, destination: "billing"));

        Assert.Contains("one property", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_handler_stages_with_the_key_of_the_message_it_handles_and_the_context_exposes_it()
    {
        await using var shop = new ShopHarness(contracts: Registry());
        BusinessKey? seen = null;
        var consumer = new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "ledger" }, shop.Meters)
            .Handle<InvoiceIssued>(async (m, ctx, ct) =>
            {
                seen = ctx.BusinessKey;
                await ctx.StageAsync(new InvoicePosted(m.Number), null, ct);
            });
        var issued = shop.Serializer.Serialize(new InvoiceIssued("INV-7", 5m));

        await consumer.OnMessageAsync(
            new IncomingEnvelope { Headers = CloudEventsHeaders.Write(issued.Header), Payload = issued.Payload, DeliveryCount = 1, Received = new Stub() },
            TestContext.Current.CancellationToken);

        Assert.Equal(new BusinessKey("InvoiceNumber", "INV-7"), seen);
        var rows = await shop.Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 100, TimeSpan.FromMinutes(1)), CancellationToken.None);
        Assert.True(EnvelopeFormat.TryRead(Assert.Single(rows).Message.Envelope.Span, out var staged, out var error), error);
        Assert.Equal(new BusinessKey("InvoiceNumber", "INV-7"), staged.BusinessKey);
    }

    [Fact]
    public async Task A_key_set_on_the_staged_message_wins_over_the_inherited_key()
    {
        await using var shop = new ShopHarness(contracts: Registry());
        var consumer = new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "ledger" }, shop.Meters)
            .Handle<InvoiceIssued>(async (m, ctx, ct) =>
                await ctx.StageAsync(new InvoicePosted(m.Number), new StageOptions { BusinessKey = new BusinessKey("Ledger", "L-1") }, ct));
        var issued = shop.Serializer.Serialize(new InvoiceIssued("INV-7", 5m));

        await consumer.OnMessageAsync(
            new IncomingEnvelope { Headers = CloudEventsHeaders.Write(issued.Header), Payload = issued.Payload, DeliveryCount = 1, Received = new Stub() },
            TestContext.Current.CancellationToken);

        var rows = await shop.Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 100, TimeSpan.FromMinutes(1)), CancellationToken.None);
        Assert.True(EnvelopeFormat.TryRead(Assert.Single(rows).Message.Envelope.Span, out var staged, out _));
        Assert.Equal(new BusinessKey("Ledger", "L-1"), staged.BusinessKey);
    }

    [Fact]
    public void The_business_key_and_claim_check_survive_the_cloudevents_headers()
    {
        var header = Samples.FullHeader();

        Assert.True(CloudEventsHeaders.TryRead(CloudEventsHeaders.Write(header), out var read, out var error), error);
        Assert.Equal(header.BusinessKey, read.BusinessKey);
        Assert.Equal(header.ClaimCheck, read.ClaimCheck);
    }

    [Fact]
    public void An_outbound_wire_name_must_be_lower_case()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            new ContractRegistryBuilder().Add("PARTNER.Invoice.Paid", 1, InvoiceJsonContext.Default.PartnerInvoicePaid, destination: "partner"));

        Assert.Contains("inboundOnly", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_inbound_only_contract_may_keep_a_mixed_case_name_and_cannot_be_staged()
    {
        var registry = new ContractRegistryBuilder()
            .Add("PARTNER.Invoice.Paid", 1, InvoiceJsonContext.Default.PartnerInvoicePaid, destination: "partner", inboundOnly: true)
            .Build();
        var serializer = new MessageSerializer(registry, _time, new MessageSerializerOptions { ServiceName = "billing" });

        Assert.True(registry.TryResolve(new ContractKey("PARTNER.Invoice.Paid", 1), out _));
        var ex = Assert.Throws<InvalidOperationException>(() => serializer.Serialize(new PartnerInvoicePaid("INV-1")));
        Assert.Contains("inbound", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_wire_profile_for_an_unknown_destination_fails_at_startup()
    {
        var services = new ServiceCollection();
        services.AddSinew();

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.AddContract(InvoiceJsonContext.Default.InvoicePosted, destination: "ledger");
            messaging.UseWireProfile("ledgr", CloudEventsWireProfile.Instance);
        }));

        Assert.Contains("ledgr", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_second_default_wire_profile_is_refused()
    {
        var services = new ServiceCollection();
        services.AddSinew();

        Assert.Throws<InvalidOperationException>(() => services.AddSinewMessaging(messaging =>
        {
            messaging.UseWireProfile(CloudEventsWireProfile.Instance);
            messaging.UseWireProfile(CloudEventsWireProfile.Instance);
        }));
    }

    private sealed class Stub : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }
}
