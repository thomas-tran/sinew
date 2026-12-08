using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Sinew;
using Sinew.Messaging;
using Sinew.Store.EntityFrameworkCore;

namespace EfCoreShop;

// #region order-placed-contract
// The wire name and version identify the contract between services. The CLR type can be renamed or moved without breaking receivers.
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity) : IIntegrationEvent;
// #endregion order-placed-contract

public sealed record OrderReceipt(Guid OrderId);

public sealed record PlaceOrder(string Sku, int Quantity) : ICommand<OrderReceipt>;

// #region place-order-handler
public sealed class PlaceOrderHandler(
    ShopDb db,
    EfCoreMessageStore<ShopDb> store,
    StoreTransactionAccessor transactions,
    IDispatcher dispatcher) : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
    {
        if (command.Quantity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(command), "An order needs a quantity of at least 1.");
        }

        var order = new Order { Id = Guid.CreateVersion7(), Sku = command.Sku, Quantity = command.Quantity };
        db.Orders.Add(order);

        // From here on, PublishAsync adds the event to this context's change tracker. Nothing is written yet.
        using var joined = transactions.Use(store.Join(db));
        await dispatcher.PublishAsync(new OrderPlaced(order.Id, order.Sku, order.Quantity), ct);

        // One SaveChanges writes the order and the event in one database transaction. If it fails, neither exists.
        await db.SaveChangesAsync(ct);
        return new OrderReceipt(order.Id);
    }
}
// #endregion place-order-handler

[JsonSerializable(typeof(OrderPlaced))]
internal sealed partial class ShopJson : JsonSerializerContext
{
}
