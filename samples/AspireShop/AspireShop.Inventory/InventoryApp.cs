using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using AspireShop.Common;
using AspireShop.ServiceDefaults;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sinew;
using Sinew.Messaging;

namespace AspireShop.Inventory;

public sealed record QuarantinedMessage(string QuarantineId, string Consumer, string Reason, string? Description, int DeliveryCount, string Status, DateTimeOffset QuarantinedAt, string? ResolvedBy);

public sealed record DiscardRequest(string Note);

public sealed record StockLevel(string Sku, int OnHand, long ReservedOrders);

public sealed record SetStock(int OnHand);

/// <summary>Builds the inventory service. A method rather than top-level statements so the end-to-end test can start it with test configuration.</summary>
public static class InventoryApp
{
    public const string AdminPolicy = "Inventory.Admin";

    public static readonly ShopService Service = new("inventory", "inventorydb", StockDatabase.Schema, StockDatabase.CreateTables);

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        builder.AddServiceDefaults();
        builder.AddDevelopmentSignIn();
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(AdminPolicy, policy => policy.RequireAuthenticatedUser().RequireClaim("role", "inventory-admin"));

        // AddInventoryModule() is generated from the IEventHandler types of this project.
        builder.Services.AddSinew().AddInventoryModule();

        // #region inventory-messaging
        builder.AddShopMessaging(Service, messaging =>
        {
            // Received: the requests to reserve and release stock. Sent: the answers, which go to the queue the saga reads.
            messaging.AddContract(ShopJson.Default.StockReservationRequested, Destinations.Inventory);
            messaging.AddContract(ShopJson.Default.StockReleaseRequested, Destinations.Inventory);
            messaging.AddContract(ShopJson.Default.StockReserved, Destinations.Orders);
            messaging.AddContract(ShopJson.Default.StockReservationFailed, Destinations.Orders);

            messaging.Subscribe(Destinations.Inventory, "inventory", subscription =>
            {
                subscription.MaxInFlight = 4;

                // A rejected message is written to the store before the queue deletes it. Storage Queues has no dead-letter queue,
                // so without this a rejected message would be gone.
                subscription.QuarantineRejected = true;

                // Delays of 1 s, 2 s, 4 s, 8 s, then reject as RetriesExhausted, for a failure that may pass (the database was down).
                subscription.FailurePolicy = FailurePolicies.ExponentialRetry(maxAttempts: 5, baseDelay: TimeSpan.FromSeconds(1), maxDelay: TimeSpan.FromSeconds(30));
            });
        });
        // #endregion inventory-messaging

        var app = builder.Build();
        app.UseSignIn();
        app.MapDefaultEndpoints();
        MapAdminEndpoints(app);
        return app;
    }

    // #region quarantine-admin
    private static void MapAdminEndpoints(WebApplication app)
    {
        // The actor is whoever the endpoint authenticated. Sinew records it with the outcome and the time but does not check it,
        // so the policy on this group is what decides who may replay or discard.
        var admin = app.MapGroup("/admin").RequireAuthorization(AdminPolicy);

        admin.MapGet("/quarantine", async (QuarantineService quarantine, CancellationToken ct) =>
            (await quarantine.ListAsync(new QuarantineQuery { Consumer = "inventory", Status = null }, ct))
                .Select(r => new QuarantinedMessage(r.Entry.QuarantineId, r.Entry.Consumer, r.Entry.Reason, r.Entry.Description, r.Entry.DeliveryCount, r.Status.ToString(), r.QuarantinedAt, r.ResolvedBy)));

        admin.MapPost("/quarantine/{id}/replay", async (string id, QuarantineService quarantine, ClaimsPrincipal user, CancellationToken ct) =>
            Results.Ok(new { outcome = (await quarantine.ReplayAsync(id, Actor(user), ct)).ToString() }));

        admin.MapPost("/quarantine/{id}/discard", async (string id, DiscardRequest request, QuarantineService quarantine, ClaimsPrincipal user, CancellationToken ct) =>
            await quarantine.DiscardAsync(id, Actor(user), request.Note, ct) ? Results.NoContent() : Results.NotFound());
        // #endregion quarantine-admin

        admin.MapPut("/products/{sku}", async (string sku, SetStock request, NpgsqlDataSource database, CancellationToken ct) =>
        {
            await using var upsert = database.CreateCommand(
                $"INSERT INTO {StockDatabase.Schema}.products (sku, on_hand) VALUES (@sku, @on_hand) ON CONFLICT (sku) DO UPDATE SET on_hand = @on_hand");
            upsert.Parameters.AddWithValue("sku", sku);
            upsert.Parameters.AddWithValue("on_hand", request.OnHand);
            await upsert.ExecuteNonQueryAsync(ct);
            return Results.NoContent();
        });

        admin.MapGet("/stock/{sku}", async (string sku, NpgsqlDataSource database, CancellationToken ct) =>
        {
            await using var select = database.CreateCommand(
                $"SELECT p.on_hand, (SELECT count(*) FROM {StockDatabase.Schema}.reservations r WHERE r.sku = p.sku) FROM {StockDatabase.Schema}.products p WHERE p.sku = @sku");
            select.Parameters.AddWithValue("sku", sku);
            await using var reader = await select.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct) ? Results.Ok(new StockLevel(sku, reader.GetInt32(0), reader.GetInt64(1))) : Results.NotFound();
        });
    }

    private static string Actor(ClaimsPrincipal user) => user.FindFirst("sub")?.Value ?? "unknown";
}
