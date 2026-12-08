using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Sinew;
using Sinew.Messaging;
using Sinew.Store.PostgreSql;

namespace OutboxShop;

// #region order-placed-contract
// The wire name and version identify the contract between services. The CLR type can be renamed or moved without breaking receivers.
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity) : IIntegrationEvent;
// #endregion order-placed-contract

public sealed record OrderReceipt(Guid OrderId);

public sealed record PlaceOrder(string Sku, int Quantity) : ICommand<OrderReceipt>;

// #region place-order-handler
public sealed class PlaceOrderHandler(
    NpgsqlDataSource database,
    PostgreSqlMessageStore store,
    StoreTransactionAccessor transactions,
    IDispatcher dispatcher) : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
    {
        if (command.Quantity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(command), "An order needs a quantity of at least 1.");
        }

        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var orderId = Guid.CreateVersion7();
        await using (var insert = new NpgsqlCommand($"INSERT INTO {ShopDatabase.Schema}.orders (id, sku, quantity) VALUES (@id, @sku, @quantity)", connection, transaction))
        {
            insert.Parameters.AddWithValue("id", orderId);
            insert.Parameters.AddWithValue("sku", command.Sku);
            insert.Parameters.AddWithValue("quantity", command.Quantity);
            await insert.ExecuteNonQueryAsync(ct);
        }

        // From here on, PublishAsync stages the event in this transaction. If anything below throws, the order and the event are both rolled back.
        using var joined = transactions.Use(store.Join(connection, transaction));
        await dispatcher.PublishAsync(new OrderPlaced(orderId, command.Sku, command.Quantity), ct);

        await transaction.CommitAsync(ct);
        return new OrderReceipt(orderId);
    }
}
// #endregion place-order-handler

[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(OrderReceipt))]
[JsonSerializable(typeof(PlaceOrderOnce))]
[JsonSerializable(typeof(PaymentReminder))]
[JsonSerializable(typeof(DailyStockReport))]
internal sealed partial class ShopJson : JsonSerializerContext
{
}
