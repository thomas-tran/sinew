using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Sinew;
using Sinew.Messaging;
using Sinew.Store.PostgreSql;

namespace OutboxShop;

// #region inventory-consumer
// The consumer host calls this handler for each OrderPlaced the "inventory" subscription receives. It runs in one store
// transaction with the inbox record: a redelivered OrderPlaced is skipped before the handler runs, so the reservation is written
// once even though the relay delivers at least once.
public sealed class ReserveStockHandler(StoreTransactionAccessor transactions) : IEventHandler<OrderPlaced>
{
    public async ValueTask HandleAsync(OrderPlaced order, CancellationToken ct)
    {
        // The PostgreSQL store hands the handler its connection and transaction, so the reservation commits with the inbox record.
        var transaction = (PostgreSqlStoreTransaction)transactions.Current!;
        await using var insert = new NpgsqlCommand(
            $"INSERT INTO {ShopDatabase.Schema}.reservations (order_id, sku, quantity) VALUES (@order_id, @sku, @quantity)",
            transaction.Connection,
            transaction.Transaction);
        insert.Parameters.AddWithValue("order_id", order.OrderId);
        insert.Parameters.AddWithValue("sku", order.Sku);
        insert.Parameters.AddWithValue("quantity", order.Quantity);
        await insert.ExecuteNonQueryAsync(ct);
    }
}
// #endregion inventory-consumer
