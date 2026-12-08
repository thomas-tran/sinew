namespace Sinew.Messaging.Tests;

internal static class Contracts
{
    public const string OrderPlacedName = "orders.order-placed";
    public const string ReserveStockName = "inventory.reserve-stock";

    public static ContractRegistry Shop() => ShopBuilder().Build();

    public static ContractRegistryBuilder ShopBuilder() => new ContractRegistryBuilder()
        .Add(OrderPlacedName, 1, ShopJsonContext.Default.OrderPlaced, destination: "orders",
            orderingKey: m => m.OrderId.ToString())
        .Add(ReserveStockName, 1, ShopJsonContext.Default.ReserveStock, destination: "inventory");
}
