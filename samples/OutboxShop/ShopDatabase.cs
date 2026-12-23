using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sinew;
using Sinew.Messaging;
using Sinew.Store.PostgreSql;
using Sinew.Transport.InMemory;

namespace OutboxShop;

public static class ShopDatabase
{
    /// <summary>One schema holds the sample business tables and the Sinew tables. A real service keeps its own tables in its own schema.</summary>
    public const string Schema = "outbox_shop";

    // #region ensure-tables
    public static async Task EnsureAsync(NpgsqlDataSource database, TimeProvider time, CancellationToken ct)
    {
        // The Sinew tables. The library takes a lock of its own.
        await PostgreSqlSchema.EnsureAsync(database, Schema, time, ct);
        await CreateShopTablesAsync(database, ct);
    }

    public static async Task CreateShopTablesAsync(NpgsqlDataSource database, CancellationToken ct)
    {
        // CREATE TABLE IF NOT EXISTS is not safe when two instances run it at once. The command runs as one transaction, which holds the lock.
        await using var command = database.CreateCommand($"""
            SELECT pg_advisory_xact_lock(hashtext('{Schema}.tables'));
            CREATE TABLE IF NOT EXISTS {Schema}.orders (id uuid PRIMARY KEY, sku text NOT NULL, quantity int NOT NULL);
            CREATE TABLE IF NOT EXISTS {Schema}.reservations (order_id uuid PRIMARY KEY, sku text NOT NULL, quantity int NOT NULL);
            """);
        await command.ExecuteNonQueryAsync(ct);
    }
    // #endregion ensure-tables

    public static async Task<long> CountAsync(NpgsqlDataSource database, string table, CancellationToken ct)
    {
        await using var command = database.CreateCommand($"SELECT count(*) FROM {Schema}.{table}");
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }
}

public static class ShopServices
{
    // #region register-shop
    public static IServiceCollection AddShop(this IServiceCollection services, NpgsqlDataSource database, Action<SinewMessagingBuilder>? configure = null)
    {
        services.AddSingleton(database);

        // AddOutboxShopModule() is generated from the handlers in this project.
        services.AddSinew().AddOutboxShopModule();

        services.AddSinewMessaging(messaging =>
        {
            messaging.ServiceName = "shop";
            messaging.UsePostgreSql(database, store => store.Schema = ShopDatabase.Schema);
            messaging.UseInMemoryTransport();
            messaging.AddContract(ShopJson.Default.OrderPlaced, destination: "orders", orderingKey: order => order.OrderId.ToString());
            messaging.AddContract(ShopJson.Default.PaymentReminder, destination: "reminders", orderingKey: reminder => reminder.OrderId.ToString());
            messaging.AddContract(ShopJson.Default.DailyStockReport, destination: "reports");

            // Stored in the database and fired once per due time, however many instances run a RecurringScheduler.
            messaging.Recurring("daily-stock-report", RecurringSchedule.Cron("0 0 6 * * *"), new DailyStockReport());

            // The inventory subscription delivers OrderPlaced to ReserveStockHandler, and UseHost() runs the relay, the receiver
            // and maintenance as hosted services. The consumer name keys the inbox, so keep it stable.
            messaging.Subscribe("orders", "inventory");
            messaging.UseHost();
            configure?.Invoke(messaging);
        });
        services.AddHealthChecks()
            .AddCheck<OutboxRelayHealthCheck>("outbox-relay")
            .AddCheck<MessageStoreHealthCheck>("message-store");
        return services;
    }
    // #endregion register-shop
}
