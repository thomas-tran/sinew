using System;
using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Sinew;
using Sinew.Messaging;

namespace MessagingAot;

[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity);

// Source-generated metadata: the messaging packages take a JsonTypeInfo, so no reflection-based JSON runs in the published binary.
[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(OrderReserved))]
[JsonSerializable(typeof(ShipmentRequested))]
[JsonSerializable(typeof(StockCounted))]
internal sealed partial class ShopJson : JsonSerializerContext
{
}

[Message("orders.order-reserved", Version = 1)]
public sealed record OrderReserved(Guid Id, string Sku) : IEvent;

[Encrypted]
[Message("shipping.shipment-requested", Version = 1)]
public sealed record ShipmentRequested(Guid OrderId, [property: PersonalData] string RecipientName);

[Message("stock.stock-counted", Version = 1)]
public sealed record StockCounted(string Sku, int Quantity) : IEvent;

public sealed class HostedSignal
{
    public SemaphoreSlim Handled { get; } = new(0);
}

public sealed class OrderReservedHandler(HostedSignal signal) : IEventHandler<OrderReserved>
{
    public ValueTask HandleAsync(OrderReserved message, CancellationToken ct)
    {
        signal.Handled.Release();
        return ValueTask.CompletedTask;
    }
}

// Registered by the generated module, like the event handler.
public sealed class StockCountedBatchHandler(HostedSignal signal) : IBatchHandler<StockCounted>
{
    public ValueTask HandleAsync(MessageBatch<StockCounted> batch, CancellationToken ct)
    {
        signal.Handled.Release();
        return ValueTask.CompletedTask;
    }
}

internal sealed class Reservations
{
    private readonly ConcurrentDictionary<Guid, int> _byOrder = new();

    public int Count => _byOrder.Count;

    public void Reserve(OrderPlaced order) => _byOrder[order.OrderId] = order.Quantity;
}

// Signals after the consumer has decided, never before.
internal sealed class SettledSink(IMessageSink inner, SemaphoreSlim settled) : IMessageSink
{
    public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
    {
        var decision = await inner.OnMessageAsync(envelope, ct);
        settled.Release();
        return decision;
    }
}
