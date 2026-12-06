using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sinew.Messaging;
using Sinew.Store.PostgreSql;
using Sinew.Transport.InMemory;

namespace OutboxShop;

/// <summary>Counts deliveries the inventory consumer has settled, so a caller can wait for them without sleeping.</summary>
public sealed class InventoryProgress : IDisposable
{
    private readonly SemaphoreSlim _settled = new(0);

    public void Settled() => _settled.Release();

    public void Dispose() => _settled.Dispose();

    public async Task WaitForAsync(int deliveries, CancellationToken ct)
    {
        for (var i = 0; i < deliveries; i++)
        {
            await _settled.WaitAsync(ct);
        }
    }
}

public static class Inventory
{
    // #region inventory-consumer
    // The handler runs in one transaction with the inbox record. A redelivered OrderPlaced is skipped before the handler runs,
    // so the reservation is written once even though the relay delivers at least once.
    public static MessageConsumer CreateConsumer(IServiceProvider services) =>
        new MessageConsumer(
                services.GetRequiredService<IMessageStore>(),
                services.GetRequiredService<MessageSerializer>(),
                services.GetRequiredService<MessageStager>(),
                services.GetRequiredService<TimeProvider>(),
                new MessageConsumerOptions { Name = "inventory" })
            .Handle<OrderPlaced>(async (order, context, ct) =>
            {
                // The PostgreSQL store hands the handler its connection and transaction, so the reservation commits with the inbox record.
                var transaction = (PostgreSqlStoreTransaction)context.Transaction;
                await using var insert = new NpgsqlCommand(
                    $"INSERT INTO {ShopDatabase.Schema}.reservations (order_id, sku, quantity) VALUES (@order_id, @sku, @quantity)",
                    transaction.Connection,
                    transaction.Transaction);
                insert.Parameters.AddWithValue("order_id", order.OrderId);
                insert.Parameters.AddWithValue("sku", order.Sku);
                insert.Parameters.AddWithValue("quantity", order.Quantity);
                await insert.ExecuteNonQueryAsync(ct);
            });
    // #endregion inventory-consumer

    // Subscribes the consumer to the destination the OrderPlaced contract is sent to. Messages arrive once the receiver is started.
    public static async Task<IReceiver> SubscribeAsync(IServiceProvider services, CancellationToken ct)
    {
        var sink = new ProgressSink(CreateConsumer(services), services.GetRequiredService<InventoryProgress>());
        var receiver = await services.GetRequiredService<InMemoryTransport>().CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "inventory", Source = "orders", MaxInFlight = 1 }, sink, ct);
        await receiver.StartAsync(ct);
        return receiver;
    }

    // Signals after the consumer has committed or skipped the delivery, never before.
    private sealed class ProgressSink(IMessageSink inner, InventoryProgress progress) : IMessageSink
    {
        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            var decision = await inner.OnMessageAsync(envelope, ct);
            progress.Settled();
            return decision;
        }
    }
}
