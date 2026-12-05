using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediatR;

// Written the way a MediatR 12 code base is written: Task-returning Handle methods, IRequest/INotification, IPublisher injected
// into handlers. Only the package differs from the original; see samples/Migration.FromMediatR for the line-level diff.
namespace CompatTests.Shop;

public sealed record Product(string Sku, string Name, decimal Price);

public sealed record OrderReceipt(Guid OrderId, decimal Total);

public sealed class ShopLog
{
    private readonly ConcurrentQueue<string> _entries = new();

    public IReadOnlyList<string> Entries => [.. _entries];

    public void Add(string entry) => _entries.Enqueue(entry);
}

public sealed class ProductCatalog
{
    private readonly Dictionary<string, Product> _products = new(StringComparer.Ordinal)
    {
        ["SKU-1"] = new("SKU-1", "Espresso machine", 249.00m),
    };

    public Product? Find(string sku) => _products.GetValueOrDefault(sku);
}

public sealed record GetProduct(string Sku) : IRequest<Product?>;

public sealed class GetProductHandler(ProductCatalog catalog, ShopLog log) : IRequestHandler<GetProduct, Product?>
{
    public Task<Product?> Handle(GetProduct request, CancellationToken cancellationToken)
    {
        log.Add("handler:GetProduct");
        return Task.FromResult(catalog.Find(request.Sku));
    }
}

public sealed record PlaceOrder(string Sku, int Quantity) : IRequest<OrderReceipt>;

public sealed class PlaceOrderHandler(ProductCatalog catalog, ShopLog log) : IRequestHandler<PlaceOrder, OrderReceipt>
{
    public Task<OrderReceipt> Handle(PlaceOrder request, CancellationToken cancellationToken)
    {
        log.Add("handler:PlaceOrder");
        var product = catalog.Find(request.Sku)
            ?? throw new InvalidOperationException($"No product with SKU {request.Sku}.");
        return Task.FromResult(new OrderReceipt(Guid.Parse("00000000-0000-0000-0000-0000000000a1"), product.Price * request.Quantity));
    }
}

/// <summary>A request with no response: MediatR's <c>IRequest</c> and <c>IRequestHandler&lt;T&gt;</c>.</summary>
public sealed record CancelOrder(Guid OrderId) : IRequest;


public sealed class CancelOrderHandler(ShopLog log) : IRequestHandler<CancelOrder>
{
    public Task Handle(CancelOrder request, CancellationToken cancellationToken)
    {
        log.Add($"handler:CancelOrder:{request.OrderId}");
        return Task.CompletedTask;
    }
}

/// <summary>The older style for a request with no response: IRequest of Unit, with a handler that returns Unit.Value.</summary>
public sealed record Ping : IRequest<Unit>;

public sealed class PingHandler : IRequestHandler<Ping, Unit>
{
    public Task<Unit> Handle(Ping request, CancellationToken cancellationToken) => Task.FromResult(Unit.Value);
}

/// <summary>Returns the token the handler received, so a test can compare it with the caller's.</summary>
public sealed record WhichToken : IRequest<CancellationToken>;

public sealed class WhichTokenHandler : IRequestHandler<WhichToken, CancellationToken>
{
    public Task<CancellationToken> Handle(WhichToken request, CancellationToken cancellationToken) => Task.FromResult(cancellationToken);
}
