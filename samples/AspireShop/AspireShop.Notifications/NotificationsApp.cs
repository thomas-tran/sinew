using System;
using System.Collections.Generic;
using System.Threading;
using AspireShop.Common;
using AspireShop.ServiceDefaults;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using Sinew;
using Sinew.Messaging;

namespace AspireShop.Notifications;

public sealed record WrittenNotification(string Kind);

/// <summary>Builds the notifications service. A method rather than top-level statements so the end-to-end test can start it with test configuration.</summary>
public static class NotificationsApp
{
    public const string ReadPolicy = "Notifications.Read";

    public static readonly ShopService Service = new("notifications", "notificationsdb", NotificationDatabase.Schema, NotificationDatabase.CreateTables);

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        builder.AddServiceDefaults();
        builder.AddDevelopmentSignIn();
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(ReadPolicy, policy => policy.RequireAuthenticatedUser().RequireClaim("scope", "notifications.read"));

        // The timeout is minutes in a real shop and seconds in the end-to-end test, so it is configuration, not a constant.
        var settings = new OrderSagaSettings(
            builder.Configuration.GetValue("Shop:Saga:OrderTimeout", TimeSpan.FromMinutes(15)),
            builder.Configuration.GetValue("Shop:Notifications:FeedbackDelay", TimeSpan.FromDays(3)));
        builder.Services.AddSingleton(settings);
        builder.Services.AddSinew();

        // #region notifications-messaging
        builder.AddShopMessaging(Service, messaging =>
        {
            // Received by the saga from the "orders" queue. OrderPlaced is encrypted, so the saga decrypts it with the same key.
            messaging.AddContract(ShopJson.Default.OrderPlaced, Destinations.Orders, encrypt: true);
            messaging.AddContract(ShopJson.Default.StockReserved, Destinations.Orders);
            messaging.AddContract(ShopJson.Default.StockReservationFailed, Destinations.Orders);

            // The saga schedules a SagaTimeout to itself, so its contract must be registered, on a queue the saga reads.
            messaging.AddSagaTimeouts(Destinations.Orders);

            // Sent by the saga.
            messaging.AddContract(ShopJson.Default.StockReservationRequested, Destinations.Inventory);
            messaging.AddContract(ShopJson.Default.StockReleaseRequested, Destinations.Inventory);
            messaging.AddContract(ShopJson.Default.OrderStatusChanged, Destinations.OrderStatus);

            // Sent by the saga, now or scheduled, and received by the batch writer.
            messaging.AddContract(ShopJson.Default.NotificationRequested, Destinations.Notifications);
            messaging.SubscribeBatch<NotificationRequested>(
                Destinations.Notifications,
                "notification-writer",
                batch =>
                {
                    // A batch closes at 50 messages, or one second after its first message arrived, whichever comes first.
                    batch.MaxSize = 50;
                    batch.MaxWait = TimeSpan.FromSeconds(1);
                    batch.IsolateFailures = true;
                },
                subscription => subscription.QuarantineRejected = true);
        });
        // #endregion notifications-messaging

        // The batch handler is resolved from a scope of its own for every batch. The host fails at start if it is missing.
        builder.Services.AddScoped<IBatchHandler<NotificationRequested>, NotificationWriter>();

        // Registered after AddShopMessaging, so the tables exist before the saga's receiver starts.
        builder.Services.AddSingleton<OrderSagaService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<OrderSagaService>());
        builder.Services.AddHealthChecks().Add(new HealthCheckRegistration("order-saga", sp => sp.GetRequiredService<OrderSagaService>(), failureStatus: null, tags: null));

        var app = builder.Build();
        app.UseSignIn();
        app.MapDefaultEndpoints();

        app.MapGet("/orders/{orderId:guid}/notifications", async (Guid orderId, NpgsqlDataSource database, CancellationToken ct) =>
        {
            await using var select = database.CreateCommand($"SELECT kind FROM {NotificationDatabase.Schema}.notifications WHERE order_id = @order ORDER BY id");
            select.Parameters.AddWithValue("order", orderId);
            var kinds = new List<WrittenNotification>();
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                kinds.Add(new WrittenNotification(reader.GetString(0)));
            }

            return kinds;
        }).RequireAuthorization(ReadPolicy);
        return app;
    }
}
