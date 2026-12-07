using System;
using System.Text.Json.Serialization;
using Sinew;

namespace AspireShop.Common;

/// <summary>
/// The logical destinations of the shop. On Azure Storage Queues each one is one queue, read by one service: the transport has no
/// topics, so an event cannot fan out to two consumers. Each message therefore has exactly one consuming service, and a service
/// that needs another service to act sends it a message of its own.
/// </summary>
public static class Destinations
{
    /// <summary>Read by the order saga in the notifications service: the order, and the inventory's answers to it.</summary>
    public const string Orders = "orders";

    /// <summary>Read by the inventory service.</summary>
    public const string Inventory = "inventory";

    /// <summary>Read by the order API, which keeps the order's visible status.</summary>
    public const string OrderStatus = "order-status";

    /// <summary>Read by the notification writer, in batches.</summary>
    public const string Notifications = "notifications";
}

// #region order-placed-contract
// Carries personal data (an email address and a postal address), so it is registered with encrypt: true everywhere it is used.
// The wire name and version identify the contract; the CLR type can move without breaking the services that receive it.
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity, string CustomerEmail, string ShippingAddress) : IIntegrationEvent;
// #endregion order-placed-contract

/// <summary>Asks the inventory to set stock aside for an order. A message with one consumer, so it is named for what was asked.</summary>
[Message("inventory.stock-reservation-requested", Version = 1)]
public sealed record StockReservationRequested(Guid OrderId, string Sku, int Quantity) : IIntegrationEvent;

/// <summary>Asks the inventory to give an order's reserved stock back. Safe to receive twice and for an order with no reservation.</summary>
[Message("inventory.stock-release-requested", Version = 1)]
public sealed record StockReleaseRequested(Guid OrderId) : IIntegrationEvent;

[Message("inventory.stock-reserved", Version = 1)]
public sealed record StockReserved(Guid OrderId) : IIntegrationEvent;

/// <summary>The stock is not there. A business answer, unlike an unknown SKU, which is a data problem and is quarantined.</summary>
[Message("inventory.stock-reservation-failed", Version = 1)]
public sealed record StockReservationFailed(Guid OrderId, string Reason) : IIntegrationEvent;

/// <summary>The saga's verdict, for the order API to show the customer: <c>confirmed</c> or <c>cancelled</c>.</summary>
[Message("orders.order-status-changed", Version = 1)]
public sealed record OrderStatusChanged(Guid OrderId, string Status, string? Reason) : IIntegrationEvent;

/// <summary>An email to write for an order. It carries no address: a real sender resolves the recipient when it sends, so this message and its table hold no personal data.</summary>
[Message("notifications.notification-requested", Version = 1)]
public sealed record NotificationRequested(Guid OrderId, string Kind) : IIntegrationEvent;

[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(StockReservationRequested))]
[JsonSerializable(typeof(StockReleaseRequested))]
[JsonSerializable(typeof(StockReserved))]
[JsonSerializable(typeof(StockReservationFailed))]
[JsonSerializable(typeof(OrderStatusChanged))]
[JsonSerializable(typeof(NotificationRequested))]
public sealed partial class ShopJson : JsonSerializerContext
{
}
