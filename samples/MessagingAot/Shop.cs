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
internal sealed partial class ShopJson : JsonSerializerContext
{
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
