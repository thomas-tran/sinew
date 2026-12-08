using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AspireShop.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Sinew;
using Sinew.Messaging;
using Sinew.Store.PostgreSql;

namespace AspireShop.OrderApi;

public sealed record OrderReceipt(Guid OrderId);

public sealed record OrderView(Guid OrderId, string Sku, int Quantity, string Status, string? StatusReason);

// #region place-order-command
// Only a signed-in shopper reaches this route over HTTP, and only with the orders.write scope. A route with no [Access] attribute
// is internal: no HTTP or message adapter can call it.
[Access(Policy = Policies.PlaceOrder, Callers = CallerKinds.User)]
public sealed record PlaceOrder(string Sku, int Quantity, string CustomerEmail, string ShippingAddress) : ICommand<OrderReceipt>;
// #endregion place-order-command

// #region get-order-query
// The caller must be a user whose claims satisfy the Orders.Read policy. The resource authorizer below then narrows that to the caller's own orders.
[Access(Policy = Policies.ReadOrder, Callers = CallerKinds.User)]
public sealed record GetOrder(Guid OrderId) : IQuery<OrderView>;
// #endregion get-order-query

public static class Policies
{
    public const string PlaceOrder = "Orders.Place";

    public const string ReadOrder = "Orders.Read";
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(PlaceOrder))]
[JsonSerializable(typeof(GetOrder))]
[JsonSerializable(typeof(OrderReceipt))]
[JsonSerializable(typeof(OrderView))]
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(HttpValidationProblemDetails))]
internal sealed partial class OrderApiJson : JsonSerializerContext
{
}

public sealed class PlaceOrderValidator : IValidator<PlaceOrder>
{
    public ValueTask<ValidationResult> ValidateAsync(PlaceOrder message, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(message.Sku) || message.Sku.Length > 64)
        {
            return new(ValidationResult.Invalid(nameof(PlaceOrder.Sku), "A SKU of 1 to 64 characters is required."));
        }

        if (message.Quantity is < 1 or > 100)
        {
            return new(ValidationResult.Invalid(nameof(PlaceOrder.Quantity), "The quantity must be from 1 to 100."));
        }

        if (string.IsNullOrWhiteSpace(message.CustomerEmail) || !message.CustomerEmail.Contains('@', StringComparison.Ordinal))
        {
            return new(ValidationResult.Invalid(nameof(PlaceOrder.CustomerEmail), "An email address is required."));
        }

        return new(string.IsNullOrWhiteSpace(message.ShippingAddress) || message.ShippingAddress.Length > 500
            ? ValidationResult.Invalid(nameof(PlaceOrder.ShippingAddress), "A shipping address of up to 500 characters is required.")
            : ValidationResult.Valid);
    }
}

// #region place-order-handler
// On an idempotent HTTP route the executor opens the store transaction and makes it current before this handler runs. The order row is
// written on that connection, so the idempotency receipt, the order and the staged OrderPlaced commit together or not at all.
public sealed class PlaceOrderHandler(StoreTransactionAccessor transactions, IDispatcher dispatcher, ICallerContext caller) : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
    {
        var transaction = transactions.Current as PostgreSqlStoreTransaction
            ?? throw new InvalidOperationException("PlaceOrder runs inside the store transaction of an idempotent route. Map it with WithIdempotency(requireKey: true).");

        var orderId = Guid.CreateVersion7();
        await using (var insert = new NpgsqlCommand(
            $"INSERT INTO {OrderDatabase.Schema}.orders (id, customer_id, sku, quantity) VALUES (@id, @customer, @sku, @quantity)",
            transaction.Connection,
            transaction.Transaction))
        {
            insert.Parameters.AddWithValue("id", orderId);
            insert.Parameters.AddWithValue("customer", caller.UserId ?? throw new InvalidOperationException("PlaceOrder is reachable by users only."));
            insert.Parameters.AddWithValue("sku", command.Sku);
            insert.Parameters.AddWithValue("quantity", command.Quantity);
            await insert.ExecuteNonQueryAsync(ct);
        }

        // Staged in the same transaction. The relay sends it after the commit; an order that rolls back sends nothing.
        await dispatcher.PublishAsync(new OrderPlaced(orderId, command.Sku, command.Quantity, command.CustomerEmail, command.ShippingAddress), ct);
        return new OrderReceipt(orderId);
    }
}
// #endregion place-order-handler

public sealed class GetOrderHandler(NpgsqlDataSource database) : IQueryHandler<GetOrder, OrderView>
{
    public async ValueTask<OrderView> HandleAsync(GetOrder query, CancellationToken ct)
    {
        await using var select = database.CreateCommand($"SELECT sku, quantity, status, status_reason FROM {OrderDatabase.Schema}.orders WHERE id = @id");
        select.Parameters.AddWithValue("id", query.OrderId);
        await using var reader = await select.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            throw new DispatchFailedException(new DispatchProblem(FailureKind.NotFound, "no-such-order", "No such order"));
        }

        return new OrderView(query.OrderId, reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3));
    }
}

// #region own-orders-only
// Runs after the policy and validation. A shopper who asks for someone else's order gets the same 404 as for an order that does not exist.
public sealed class OwnOrdersOnly(NpgsqlDataSource database) : IResourceAuthorizer<GetOrder>
{
    public async ValueTask<AuthorizationOutcome> AuthorizeAsync(GetOrder message, ICallerContext caller, CancellationToken ct)
    {
        await using var select = database.CreateCommand($"SELECT customer_id FROM {OrderDatabase.Schema}.orders WHERE id = @id");
        select.Parameters.AddWithValue("id", message.OrderId);
        var owner = await select.ExecuteScalarAsync(ct) as string;
        return owner is not null && owner == caller.UserId ? AuthorizationOutcome.Allow : AuthorizationOutcome.NotFound;
    }
}
// #endregion own-orders-only

// #region order-status-handler
// The saga's verdict arrives as an event from the notifications service. The status only moves out of "placed", so a repeated or late
// message cannot flip a final status; the inbox already runs this handler once per message.
public sealed class OrderStatusChangedHandler(StoreTransactionAccessor transactions) : IEventHandler<OrderStatusChanged>
{
    public async ValueTask HandleAsync(OrderStatusChanged message, CancellationToken ct)
    {
        var transaction = (PostgreSqlStoreTransaction)transactions.Current!;
        await using var update = new NpgsqlCommand(
            $"UPDATE {OrderDatabase.Schema}.orders SET status = @status, status_reason = @reason WHERE id = @id AND status = 'placed'",
            transaction.Connection,
            transaction.Transaction);
        update.Parameters.AddWithValue("id", message.OrderId);
        update.Parameters.AddWithValue("status", message.Status);
        update.Parameters.AddWithValue("reason", (object?)message.Reason ?? DBNull.Value);
        await update.ExecuteNonQueryAsync(ct);
    }
}
// #endregion order-status-handler

public static class OrderDatabase
{
    public const string Schema = "orders";

    public const string CreateTables = $"""
        CREATE TABLE IF NOT EXISTS {Schema}.orders (
            id uuid PRIMARY KEY,
            customer_id text NOT NULL,
            sku text NOT NULL,
            quantity int NOT NULL,
            status text NOT NULL DEFAULT 'placed',
            status_reason text NULL,
            placed_at timestamptz NOT NULL DEFAULT now());
        """;
}
