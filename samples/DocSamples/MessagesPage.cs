using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Sinew;

namespace DocSamples.MessagesPage;

public sealed record ProductDto(string Sku, string Name);

public sealed record OrderReceipt(Guid OrderId);

public sealed record OrderLine(string Sku, int Quantity);

// #region kinds
// A query reads data and returns a result.
public sealed record GetProduct(string Sku) : IQuery<ProductDto>;

// A command changes state in this service. This one returns a value.
public sealed record PlaceOrder(Guid CartId, string City) : ICommand<OrderReceipt>;

// A command with no result.
public sealed record AddToCart(Guid CartId, string Sku, int Quantity) : ICommand;

// A local event tells other parts of this process that something happened.
public sealed record CartAbandoned(Guid CartId, Guid CustomerId) : IEvent;

// A stream query returns items over time.
public sealed record WatchStock(string Sku) : IStreamQuery<int>;
// #endregion kinds

// #region integration-event
// The wire name and version identify the contract. The record can be renamed or moved without breaking receivers.
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(
    Guid OrderId,
    string Sku,
    int Quantity,
    string? Currency = null) : IIntegrationEvent;  // an optional property added later keeps Version = 1
// #endregion integration-event

// #region wire-name-and-business-key
[Message("pricing.price-changed", Version = 1)]
public sealed record PriceChanged(
    [property: BusinessKey("sku")] string Sku,
    [property: JsonPropertyName("price")] decimal Price) : IIntegrationEvent;
// #endregion wire-name-and-business-key

// #region new-version
// A breaking change is a new version of the same wire name, as a separate type. Both are registered,
// and the handlers for both stay in the service until version 1 can no longer arrive.
[Message("orders.order-placed", Version = 2)]
public sealed record OrderPlacedV2(Guid OrderId, IReadOnlyList<OrderLine> Lines) : IIntegrationEvent;
// #endregion new-version

public sealed class GetProductHandler : IQueryHandler<GetProduct, ProductDto>
{
    public ValueTask<ProductDto> HandleAsync(GetProduct query, CancellationToken ct) => new(new ProductDto(query.Sku, "Lamp"));
}

public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) => new(new OrderReceipt(Guid.CreateVersion7()));
}

public sealed class AddToCartHandler : ICommandHandler<AddToCart>
{
    public ValueTask HandleAsync(AddToCart command, CancellationToken ct) => ValueTask.CompletedTask;
}

public sealed class WatchStockHandler : IStreamQueryHandler<WatchStock, int>
{
    public async IAsyncEnumerable<int> HandleAsync(WatchStock query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        yield return 3;
        await Task.CompletedTask;
    }
}
