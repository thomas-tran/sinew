using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Sinew.Messaging;

namespace Sinew.Interop.Tests;

// ===========================================================================================================================
// SYNTHETIC FIXTURES. Every message here was invented from the shape the adoption brief describes. None was recorded from an
// existing system, and the broker is a fake Service Bus client seam, not Service Bus. These tests show what Sinew writes and reads
// at the SDK message level; they do not show that a real partner's recordings read or write correctly.
// Characterisation versus new behaviour: the tests that only pin the behaviour tier 1.6 to 1.8 already built say so in their summary.
// ===========================================================================================================================

/// <summary>Golden messages in both directions, at the level a Service Bus SDK client sees: application properties, subject, correlation ID, body.</summary>
public sealed class BrokerGoldenMessageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IReadOnlyDictionary<string, object> Properties(ServiceBusReceivedMessage message) => message.ApplicationProperties;

    /// <summary>Characterises the writer: the exact properties a non-Sinew consumer finds on a message Sinew sent through the Service Bus transport.</summary>
    [Fact]
    public async Task SYNTHETIC_a_non_sinew_consumer_reads_a_sinew_message_as_plain_string_properties_and_a_json_body()
    {
        await using var world = new ServiceBusWorld();
        await world.StageAsync(
            new OrderPlaced("SO-1001", "SKU-1", 2),
            new StageOptions { MessageId = "SO-1001/placed", CorrelationId = "case-4711/2026" });

        await world.RelayAsync(Ct);
        var message = Assert.Single(await world.ReadRawAsync(ServiceBusWorld.OrdersTopic, "billing", ct: Ct));

        var expected = new Dictionary<string, object>
        {
            ["MessageId"] = "SO-1001/placed",
            ["CorrelationId"] = "case-4711/2026",
            ["MessageType"] = "orders.order-placed",
            ["ContractVersion"] = "1",
            ["Timestamp"] = "2026-12-05T10:00:00.000Z",
            ["Producer"] = "shop-orders",
            ["OrderNumber"] = "SO-1001",
        };
        Assert.Equal(expected, Properties(message).Where(p => p.Key != "traceparent").ToDictionary(p => p.Key, p => p.Value));
        Assert.All(Properties(message).Values, value => Assert.IsType<string>(value));
        Assert.Equal("SO-1001/placed", message.MessageId);
        Assert.Equal("case-4711/2026", message.CorrelationId);
        Assert.Equal("orders.order-placed", message.Subject);
        Assert.Equal("application/json", message.ContentType);
        using var body = JsonDocument.Parse(message.Body.ToMemory());
        Assert.Equal("SO-1001", body.RootElement.GetProperty("orderNumber").GetString());
        Assert.Equal("SKU-1", body.RootElement.GetProperty("sku").GetString());
        Assert.Equal(2, body.RootElement.GetProperty("quantity").GetInt32());
    }

    [Fact]
    public async Task SYNTHETIC_a_sinew_message_carries_no_cloudevents_or_transport_properties_a_partner_would_trip_over()
    {
        await using var world = new ServiceBusWorld();
        await world.StageAsync(new OrderPlaced("SO-1", "SKU-1", 1));

        await world.RelayAsync(Ct);
        var message = Assert.Single(await world.ReadRawAsync(ServiceBusWorld.OrdersTopic, "billing", ct: Ct));

        Assert.DoesNotContain(Properties(message).Keys, k => k.StartsWith("ce_", StringComparison.Ordinal) || k.StartsWith("sinew.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SYNTHETIC_an_empty_body_is_the_empty_object_on_the_broker_when_the_option_is_on()
    {
        await using var world = new ServiceBusWorld(emptyBodyAsObject: true);
        await world.StageAsync(new NudgeRequested());

        await world.RelayAsync(Ct);
        var message = Assert.Single(await world.ReadRawAsync(ServiceBusWorld.OrdersTopic, "billing", ct: Ct));

        Assert.Equal("{}", Encoding.UTF8.GetString(message.Body.ToMemory().Span));
        using var body = JsonDocument.Parse(message.Body.ToMemory());
        Assert.Equal(JsonValueKind.Object, body.RootElement.ValueKind);
        Assert.Empty(body.RootElement.EnumerateObject());
    }

    /// <summary>Characterises the default: with the option off the body is empty, which a consumer that insists on JSON cannot parse.</summary>
    [Fact]
    public async Task SYNTHETIC_an_empty_body_is_zero_bytes_on_the_broker_when_the_option_is_off()
    {
        await using var world = new ServiceBusWorld(emptyBodyAsObject: false);
        await world.StageAsync(new NudgeRequested());

        await world.RelayAsync(Ct);
        var message = Assert.Single(await world.ReadRawAsync(ServiceBusWorld.OrdersTopic, "billing", ct: Ct));

        Assert.Equal(0, message.Body.ToMemory().Length);
    }

    private static ServiceBusMessage PartnerShipment() => new("{\"orderNumber\":\"SO-1001\",\"carrier\":\"DHL\"}")
    {
        MessageId = "FUL-2026-77",
        CorrelationId = "case-4711/2026",
        Subject = "Fulfilment.ShipmentDispatched",
        ContentType = "application/json",
        ApplicationProperties =
        {
            ["MessageType"] = "Fulfilment.ShipmentDispatched",
            ["ContractVersion"] = "1",
            ["Timestamp"] = "2026-12-05T11:30:00.000Z",
            ["Producer"] = "fulfilment-erp",
            ["OrderNumber"] = "SO-1001",
        },
    };

    /// <summary>Characterises the reader on a message written by a publisher that does not use Sinew, delivered through the real receiver.</summary>
    [Fact]
    public async Task SYNTHETIC_sinew_reads_a_message_written_by_a_partner_publisher_and_completes_it()
    {
        await using var world = new ServiceBusWorld();
        ShipmentDispatched? handled = null;
        ConsumeContext? seen = null;
        var sink = new SignallingSink(world.Consumer().Handle<ShipmentDispatched>((message, context, _) =>
        {
            handled = message;
            seen = context;
            return default;
        }));
        await world.ListenAsync(ServiceBusWorld.FulfilmentQueue, "orders-service", sink);

        await world.PartnerPublishesAsync(PartnerShipment());
        await sink.NextDecisionAsync();
        await Eventually.UntilAsync(() => world.Fulfilment.Pending().Length == 0);

        Assert.Equal(new ShipmentDispatched("SO-1001", "DHL"), handled);
        Assert.Equal("FUL-2026-77", seen!.Header.Id);
        Assert.Equal("case-4711/2026", seen.Header.CorrelationId);
        Assert.Equal("fulfilment-erp", seen.Header.Source);
        Assert.Equal(new BusinessKey("OrderNumber", "SO-1001"), seen.BusinessKey);
        Assert.Empty(world.Fulfilment.DeadLetters());
    }

    public static TheoryData<string, object> TypedTimestamps => new()
    {
        { "DateTime (UTC)", new DateTime(2026, 12, 5, 11, 30, 0, 123, DateTimeKind.Utc) },
        { "DateTimeOffset", new DateTimeOffset(2026, 12, 5, 11, 30, 0, 123, TimeSpan.Zero) },
    };

    /// <summary>
    /// A publisher that writes the AMQP timestamp type, not text, still has its time read to the millisecond. Found by writing this
    /// test: text conversion of a typed value must not lose precision or the time zone.
    /// </summary>
    [Theory]
    [MemberData(nameof(TypedTimestamps))]
    public async Task SYNTHETIC_a_partner_timestamp_written_as_a_typed_value_is_read_to_the_millisecond_in_utc(string kind, object timestamp)
    {
        Assert.NotNull(kind);
        await using var world = new ServiceBusWorld();
        ConsumeContext? seen = null;
        var sink = new SignallingSink(world.Consumer().Handle<ShipmentDispatched>((_, context, _) =>
        {
            seen = context;
            return default;
        }));
        await world.ListenAsync(ServiceBusWorld.FulfilmentQueue, "orders-service", sink);
        var message = PartnerShipment();
        message.ApplicationProperties["Timestamp"] = timestamp;

        await world.PartnerPublishesAsync(message);
        await sink.NextDecisionAsync();

        Assert.Equal(new DateTimeOffset(2026, 12, 5, 11, 30, 0, 123, TimeSpan.Zero), seen!.Header.Time);
    }

    /// <summary>Characterises the reader: whole-number properties written as numbers (a version, an order number) are read as their digits.</summary>
    [Fact]
    public async Task SYNTHETIC_a_partner_version_and_business_key_written_as_numbers_are_read_as_digits()
    {
        await using var world = new ServiceBusWorld();
        ConsumeContext? seen = null;
        var sink = new SignallingSink(world.Consumer().Handle<ShipmentDispatched>((_, context, _) =>
        {
            seen = context;
            return default;
        }));
        await world.ListenAsync(ServiceBusWorld.FulfilmentQueue, "orders-service", sink);
        var message = PartnerShipment();
        message.ApplicationProperties["ContractVersion"] = 1;
        message.ApplicationProperties["OrderNumber"] = 1001L;

        await world.PartnerPublishesAsync(message);
        await sink.NextDecisionAsync();

        Assert.Equal(1, seen!.Header.Contract.Version);
        Assert.Equal(new BusinessKey("OrderNumber", "1001"), seen.BusinessKey);
    }

    /// <summary>A Sinew message sent through the transport is read back by a Sinew consumer with the same identity.</summary>
    [Fact]
    public async Task SYNTHETIC_message_id_correlation_id_and_business_key_survive_the_trip_through_the_broker()
    {
        await using var world = new ServiceBusWorld();
        ConsumeContext? seen = null;
        OrderPlaced? handled = null;
        var sink = new SignallingSink(world.Consumer().Handle<OrderPlaced>((message, context, _) =>
        {
            handled = message;
            seen = context;
            return default;
        }));
        await world.ListenAsync(ServiceBusWorld.OrdersTopic, "billing", sink);
        await world.StageAsync(
            new OrderPlaced("SO-2002", "SKU-9", 3),
            new StageOptions { MessageId = "SO-2002/placed", CorrelationId = "case-9/2026" });

        await world.RelayAsync(Ct);
        await sink.NextDecisionAsync();

        Assert.Equal(new OrderPlaced("SO-2002", "SKU-9", 3), handled);
        Assert.Equal("SO-2002/placed", seen!.Header.Id);
        Assert.Equal("case-9/2026", seen.Header.CorrelationId);
        Assert.Equal(new BusinessKey("OrderNumber", "SO-2002"), seen.BusinessKey);
        Assert.Equal("orders-service:SO-2002/placed", seen.IdempotencyKey);
    }
}
