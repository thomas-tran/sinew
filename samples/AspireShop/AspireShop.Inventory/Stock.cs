using System;
using System.Threading;
using System.Threading.Tasks;
using AspireShop.Common;
using Npgsql;
using Sinew;
using Sinew.Messaging;
using Sinew.Store.PostgreSql;

namespace AspireShop.Inventory;

// #region reserve-stock-handler
// The consumer host calls this for each StockReservationRequested the "inventory" subscription receives. It runs in the store
// transaction that records the inbox row: the stock change, the reservation, the reply and the inbox record commit together, so a
// request that the queue delivers twice reserves once.
public sealed class ReserveStockHandler(StoreTransactionAccessor transactions, IDispatcher dispatcher) : IEventHandler<StockReservationRequested>
{
    public async ValueTask HandleAsync(StockReservationRequested request, CancellationToken ct)
    {
        var transaction = (PostgreSqlStoreTransaction)transactions.Current!;

        await using var take = new NpgsqlCommand(
            $"UPDATE {StockDatabase.Schema}.products SET on_hand = on_hand - @quantity WHERE sku = @sku AND on_hand >= @quantity",
            transaction.Connection,
            transaction.Transaction);
        take.Parameters.AddWithValue("sku", request.Sku);
        take.Parameters.AddWithValue("quantity", request.Quantity);
        if (await take.ExecuteNonQueryAsync(ct) == 1)
        {
            await using var reserve = new NpgsqlCommand(
                $"INSERT INTO {StockDatabase.Schema}.reservations (order_id, sku, quantity) VALUES (@order, @sku, @quantity)",
                transaction.Connection,
                transaction.Transaction);
            reserve.Parameters.AddWithValue("order", request.OrderId);
            reserve.Parameters.AddWithValue("sku", request.Sku);
            reserve.Parameters.AddWithValue("quantity", request.Quantity);
            await reserve.ExecuteNonQueryAsync(ct);
            await dispatcher.PublishAsync(new StockReserved(request.OrderId), ct);
            return;
        }

        if (!await ProductExistsAsync(transaction, request.Sku, ct))
        {
            // A SKU the catalog has never heard of is a data problem, not a business answer: retrying cannot fix it. Rejecting parks
            // the message in the quarantine (the subscription sets QuarantineRejected), and an operator replays it once the product
            // exists. The description must not quote the payload.
            throw new RejectMessageException("unknown-sku", "The catalog has no product for the SKU of this reservation request.");
        }

        await dispatcher.PublishAsync(new StockReservationFailed(request.OrderId, "out-of-stock"), ct);
    }

    private static async Task<bool> ProductExistsAsync(PostgreSqlStoreTransaction transaction, string sku, CancellationToken ct)
    {
        await using var exists = new NpgsqlCommand($"SELECT 1 FROM {StockDatabase.Schema}.products WHERE sku = @sku", transaction.Connection, transaction.Transaction);
        exists.Parameters.AddWithValue("sku", sku);
        return await exists.ExecuteScalarAsync(ct) is not null;
    }
}
// #endregion reserve-stock-handler

// #region release-stock-handler
// Compensation. The saga asks for it when it gave up on an order whose reservation may still arrive. Receiving it twice, or for an
// order with no reservation, changes nothing, because the reservation row is deleted in the same statement that finds it.
public sealed class ReleaseStockHandler(StoreTransactionAccessor transactions) : IEventHandler<StockReleaseRequested>
{
    public async ValueTask HandleAsync(StockReleaseRequested request, CancellationToken ct)
    {
        var transaction = (PostgreSqlStoreTransaction)transactions.Current!;
        await using var release = new NpgsqlCommand(
            $"""
            WITH released AS (DELETE FROM {StockDatabase.Schema}.reservations WHERE order_id = @order RETURNING sku, quantity)
            UPDATE {StockDatabase.Schema}.products p SET on_hand = p.on_hand + r.quantity FROM released r WHERE p.sku = r.sku
            """,
            transaction.Connection,
            transaction.Transaction);
        release.Parameters.AddWithValue("order", request.OrderId);
        await release.ExecuteNonQueryAsync(ct);
    }
}
// #endregion release-stock-handler

public static class StockDatabase
{
    public const string Schema = "inventory";

    // Two products so the sample can show both outcomes without an admin call: plenty of SKU-1, one of SKU-LOW. Seed data for development.
    public const string CreateTables = $"""
        CREATE TABLE IF NOT EXISTS {Schema}.products (sku text PRIMARY KEY, on_hand int NOT NULL CHECK (on_hand >= 0));
        CREATE TABLE IF NOT EXISTS {Schema}.reservations (order_id uuid PRIMARY KEY, sku text NOT NULL, quantity int NOT NULL);
        INSERT INTO {Schema}.products (sku, on_hand) VALUES ('SKU-1', 100), ('SKU-LOW', 1) ON CONFLICT (sku) DO NOTHING;
        """;
}
