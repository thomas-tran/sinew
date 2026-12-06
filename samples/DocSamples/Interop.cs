using System.Threading;
using System.Threading.Tasks;
using Sinew;
using System.Text.Json.Serialization;
using Sinew.Interop;
using Sinew.Messaging;

namespace DocSamples.Interop;

// #region outbound-contract
/// <summary>Sent by this service. The wire name is ours, so it is lower case.</summary>
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced([property: BusinessKey("OrderNumber")] string OrderNumber, string Sku, int Quantity);
// #endregion outbound-contract

// #region inbound-contract
/// <summary>Only received. The fulfilment system owns the name, so it keeps its own spelling.</summary>
[Message("Fulfilment.ShipmentDispatched", Version = 1)]
public sealed record ShipmentDispatched(string OrderNumber, string Carrier);
// #endregion inbound-contract

/// <summary>Sent when a shipment is recorded.</summary>
[Message("orders.shipment-recorded", Version = 1)]
public sealed record ShipmentRecorded([property: BusinessKey("OrderNumber")] string OrderNumber);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(ShipmentDispatched))]
[JsonSerializable(typeof(ShipmentRecorded))]
public sealed partial class InteropJsonContext : JsonSerializerContext
{
}

public static class InteropSetup
{
    // #region configure-partner-route
    public static void ConfigurePartnerRoute(SinewMessagingBuilder messaging)
    {
        messaging.AddContract(InteropJsonContext.Default.OrderPlaced, destination: "orders");
        messaging.AddContract(InteropJsonContext.Default.ShipmentDispatched, destination: "fulfilment", inboundOnly: true);
        messaging.AddContract(InteropJsonContext.Default.ShipmentRecorded, destination: "orders");

        var options = new PlainPropertiesOptions
        {
            // The partner knows this service by this name, not by the service name in the envelope.
            ProducerName = "shop-orders",
            MessageIdProperty = "MessageId",
            MessageTypeProperty = "MessageType",
        };

        // On a received message, the first of these properties that is present becomes the business key.
        options.BusinessKeyProperties.Add("OrderNumber");

        // Only the fulfilment route uses the profile. Every other route keeps CloudEvents.
        messaging.UseWireProfile("fulfilment", new PlainPropertiesProfile(options));
    }
    // #endregion configure-partner-route

    // #region type-sources
    public static PlainPropertiesProfile ProfileThatTrustsOnlyTheTypeProperty()
    {
        var options = new PlainPropertiesOptions();

        // Default order: the type property, then the broker subject. A message that names two different types is rejected.
        options.TypeSources.Clear();
        options.TypeSources.Add(TypeSource.MessageTypeProperty);
        return new PlainPropertiesProfile(options);
    }
    // #endregion type-sources

    // #region empty-body
    public static PlainPropertiesProfile ProfileForPartnersThatRefuseAnEmptyBody()
    {
        // Writes {} for a message with no payload and reads {} as no payload.
        return new PlainPropertiesProfile(new PlainPropertiesOptions { EmptyBodyAsObject = true });
    }
    // #endregion empty-body

    // #region default-profile
    public static void UseOnePlainProfileForEveryRoute(SinewMessagingBuilder messaging)
    {
        messaging.UseWireProfile(new PlainPropertiesProfile(new PlainPropertiesOptions { ProducerName = "shop-orders" }));
    }
    // #endregion default-profile

    // #region accept-changed-payload
    public static void ConsumeShipmentUpdatesUnderOneId(SinewMessagingBuilder messaging)
    {
        // The default refuses an ID that arrives again with a different payload (IdConflict).
        // This consumer's producer sends an updated shipment under the same ID, so it runs the handler again.
        messaging.Subscribe("fulfilment", "orders-service", subscription =>
            subscription.Dedupe = DedupeStrategies.InboxAcceptingChangedPayload);
    }
    // #endregion accept-changed-payload
}

public static class InteropStaging
{
    // #region stage-with-string-ids
    public static ValueTask<string> PlaceAsync(MessageStager stager, IStoreTransaction transaction, CancellationToken ct) =>
        stager.StageAsync(
            transaction,
            new OrderPlaced("SO-1001", "SKU-1", 2),
            new StageOptions
            {
                // Any text up to EnvelopeFormat.MaxIdLength characters. Longer text is refused, never cut short.
                MessageId = "SO-1001/placed",
                CorrelationId = "case-4711/2026",
            },
            ct);
    // #endregion stage-with-string-ids

    // #region business-key-option
    public static ValueTask<string> PlaceWithAnotherKeyAsync(MessageStager stager, IStoreTransaction transaction, CancellationToken ct) =>
        stager.StageAsync(
            transaction,
            new OrderPlaced("SO-1001", "SKU-1", 2),
            // Overrides the property marked [BusinessKey] on the message type.
            new StageOptions { BusinessKey = new BusinessKey("CustomerCase", "C-77") },
            ct);
    // #endregion business-key-option

    // #region claim-check-pointer
    public static StageOptions PointerToAnExternalBlob() =>
        // Carried as a plain property. Sinew does not store or fetch the blob. The plain profile refuses a message
        // that has both this pointer and a payload, so use it with a message type whose payload is empty.
        new() { ClaimCheck = "https://blobs.example/claims/42" };
    // #endregion claim-check-pointer
}

public static class InteropHandlers
{
    // #region handler-business-key
    public static MessageConsumer HandleShipments(MessageConsumer consumer) =>
        consumer.Handle<ShipmentDispatched>(async (shipment, context, ct) =>
        {
            // The key the producer sent, read from the property named in BusinessKeyProperties.
            var orderNumber = context.BusinessKey?.Value ?? shipment.OrderNumber;

            // A message staged here carries the same business key unless it sets its own, so the chain can be found by order number.
            await context.StageAsync(new ShipmentRecorded(orderNumber), null, ct);
        });
    // #endregion handler-business-key
}
