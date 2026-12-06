using System;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using Sinew;
using Sinew.Messaging;
using Sinew.Store.PostgreSql;

namespace OutboxShop;

[Message("orders.payment-reminder", Version = 1)]
public sealed record PaymentReminder(Guid OrderId) : IIntegrationEvent;

[Message("inventory.daily-report", Version = 1)]
public sealed record DailyStockReport : IIntegrationEvent;

/// <summary>An order placed at most once per key, however many times the client retries.</summary>
public sealed record PlaceOrderOnce(string Key, string Sku, int Quantity) : ICommand<OrderReceipt>;

public static class Reminders
{
    // #region schedule-reminder
    // The reminder goes through the same outbox as PublishAsync, so it is stored with the business write when a transaction is current.
    // It survives a restart: the relay sends it once its time has come, whichever process is running then.
    public static ValueTask<ScheduledMessageId> RemindInADayAsync(IMessageScheduler scheduler, Guid orderId, CancellationToken ct) =>
        scheduler.ScheduleAsync(new PaymentReminder(orderId), TimeSpan.FromHours(24), ct);
    // #endregion schedule-reminder

    // #region cancel-reminder
    // True when the reminder was still waiting. False when it was already sent, claimed by a relay, cancelled before or never existed,
    // so a payment handler must not assume the reminder is gone.
    public static ValueTask<bool> PaidAsync(IMessageScheduler scheduler, ScheduledMessageId reminder, CancellationToken ct) =>
        scheduler.CancelScheduledAsync(reminder, ct);
    // #endregion cancel-reminder
}

// #region place-order-once-handler
public sealed class PlaceOrderOnceHandler(
    NpgsqlDataSource database,
    PostgreSqlMessageStore store,
    StoreTransactionAccessor transactions,
    IdempotentExecutor idempotency,
    IMessageScheduler scheduler,
    IDispatcher dispatcher) : ICommandHandler<PlaceOrderOnce, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrderOnce command, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // The executor joins this transaction, so the receipt, the order, the event and the reminder commit together or not at all.
        using var joined = transactions.Use(store.Join(connection, transaction));
        var outcome = await idempotency.ExecuteAsync(
            "place-order",
            command.Key,
            command,
            async token =>
            {
                var orderId = Guid.CreateVersion7();
                await using (var insert = new NpgsqlCommand($"INSERT INTO {ShopDatabase.Schema}.orders (id, sku, quantity) VALUES (@id, @sku, @quantity)", connection, transaction))
                {
                    insert.Parameters.AddWithValue("id", orderId);
                    insert.Parameters.AddWithValue("sku", command.Sku);
                    insert.Parameters.AddWithValue("quantity", command.Quantity);
                    await insert.ExecuteNonQueryAsync(token);
                }

                await dispatcher.PublishAsync(new OrderPlaced(orderId, command.Sku, command.Quantity), token);
                await Reminders.RemindInADayAsync(scheduler, orderId, token);
                return new OrderReceipt(orderId);
            },
            ShopJson.Default.PlaceOrderOnce,
            ShopJson.Default.OrderReceipt,
            ct: ct);

        if (outcome.Status == IdempotencyStatus.RequestMismatch)
        {
            throw new InvalidOperationException($"The key '{command.Key}' was already used for a different order.");
        }

        // A replay wrote nothing; committing it only ends the transaction. A throw above rolls everything back.
        await transaction.CommitAsync(ct);
        return outcome.Value!;
    }
}
// #endregion place-order-once-handler
