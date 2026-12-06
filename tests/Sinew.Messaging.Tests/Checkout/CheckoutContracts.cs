namespace Sinew.Messaging.Tests.Checkout;

internal static class CheckoutContracts
{
    public static ContractRegistry Registry() => Contracts.ShopBuilder()
        .Add("inventory.stock-reserved", 1, CheckoutJsonContext.Default.StockReserved, destination: "orders")
        .Add("inventory.stock-reservation-failed", 1, CheckoutJsonContext.Default.StockReservationFailed, destination: "orders")
        .Add("inventory.stock-released", 1, CheckoutJsonContext.Default.StockReleased, destination: "orders")
        .Add("inventory.release-stock", 1, CheckoutJsonContext.Default.ReleaseStock, destination: "inventory")
        .Add("payments.authorize-payment", 1, CheckoutJsonContext.Default.AuthorizePayment, destination: "payments")
        .Add("payments.payment-authorized", 1, CheckoutJsonContext.Default.PaymentAuthorized, destination: "orders")
        .Add("payments.payment-declined", 1, CheckoutJsonContext.Default.PaymentDeclined, destination: "orders")
        .Add("payments.void-payment", 1, CheckoutJsonContext.Default.VoidPayment, destination: "payments")
        .Add("orders.order-confirmed", 1, CheckoutJsonContext.Default.OrderConfirmed, destination: "shipping")
        .Add("shipping.order-shipped", 1, CheckoutJsonContext.Default.OrderShipped, destination: "orders")
        .Add("orders.order-cancelled", 1, CheckoutJsonContext.Default.OrderCancelled, destination: "events")
        .AddSagaTimeouts("orders")
        .Build();
}
