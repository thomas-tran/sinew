using System;
using System.Text.Json.Serialization;

namespace Sinew.Messaging.Tests;

public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity);

public sealed record OrderPlacedV2(Guid OrderId, string Sku, int Quantity, string Currency);

public sealed record ReserveStock(Guid OrderId, string Sku, int Quantity);

[JsonSerializable(typeof(OrderPlaced))]
[JsonSerializable(typeof(OrderPlacedV2))]
[JsonSerializable(typeof(ReserveStock))]
internal sealed partial class ShopJsonContext : JsonSerializerContext
{
}
