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

public sealed record PlaceOrder(string Sku, int Quantity) : IRequest<OrderReceipt>, IAudited;

public sealed class PlaceOrderHandler(ProductCatalog catalog, ShopLog log, IPublisher publisher) : IRequestHandler<PlaceOrder, OrderReceipt>
{
    public async Task<OrderReceipt> Handle(PlaceOrder request, CancellationToken cancellationToken)
    {
        log.Add("handler:PlaceOrder");
        var product = catalog.Find(request.Sku)
            ?? throw new InvalidOperationException($"No product with SKU {request.Sku}.");

        var orderId = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
        await publisher.Publish(new OrderPlaced(orderId, request.Sku, request.Quantity), cancellationToken);
        return new OrderReceipt(orderId, product.Price * request.Quantity);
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
    public Task<Unit> Handle(Ping request, CancellationToken cancellationToken) => Unit.Task;
}

/// <summary>Returns the token the handler received, so a test can compare it with the caller's.</summary>
public sealed record WhichToken : IRequest<CancellationToken>;

public sealed class WhichTokenHandler : IRequestHandler<WhichToken, CancellationToken>
{
    public Task<CancellationToken> Handle(WhichToken request, CancellationToken cancellationToken) => Task.FromResult(cancellationToken);
}

public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity) : INotification;

public sealed class ReserveStockOnOrderPlaced(ShopLog log) : INotificationHandler<OrderPlaced>
{
    public Task Handle(OrderPlaced notification, CancellationToken cancellationToken)
    {
        log.Add("reserve-stock");
        return Task.CompletedTask;
    }
}

public sealed class SendOrderConfirmationEmail(ShopLog log) : INotificationHandler<OrderPlaced>
{
    public Task Handle(OrderPlaced notification, CancellationToken cancellationToken)
    {
        log.Add("email");
        return Task.CompletedTask;
    }
}

/// <summary>Nobody handles this one.</summary>
public sealed record ProductViewed(string Sku) : INotification;

/// <summary>Two handlers for one notification; the first by name fails, so the second shows whether a failure stops the loop.</summary>
public sealed record PaymentCaptured(Guid OrderId) : INotification;

public sealed class BrokenLedgerHandler(ShopLog log) : INotificationHandler<PaymentCaptured>
{
    public Task Handle(PaymentCaptured notification, CancellationToken cancellationToken)
    {
        log.Add("ledger");
        throw new InvalidOperationException("Ledger is unavailable.");
    }
}

public sealed class WarehouseHandler(ShopLog log) : INotificationHandler<PaymentCaptured>
{
    public Task Handle(PaymentCaptured notification, CancellationToken cancellationToken)
    {
        log.Add("warehouse");
        return Task.CompletedTask;
    }
}

public sealed class AuditLog
{
    private readonly ConcurrentQueue<string> _entries = new();

    public IReadOnlyList<string> Entries => [.. _entries];

    public void Add(string entry) => _entries.Enqueue(entry);
}

/// <summary>A handler of the base interface: it receives every notification.</summary>
public sealed class AuditEveryNotification(AuditLog audit) : INotificationHandler<INotification>
{
    public Task Handle(INotification notification, CancellationToken cancellationToken)
    {
        audit.Add(notification.GetType().Name);
        return Task.CompletedTask;
    }
}

/// <summary>Counts products; its response is a value type.</summary>
public sealed record CountProducts : IRequest<int>;

public sealed class CountProductsHandler : IRequestHandler<CountProducts, int>
{
    public Task<int> Handle(CountProducts request, CancellationToken cancellationToken) => Task.FromResult(1);
}

/// <summary>A route written against Sinew contracts, next to the MediatR-shaped ones.</summary>
public sealed record NativeGreeting(string Name) : Sinew.IQuery<string>;

public sealed class NativeGreetingHandler : Sinew.IQueryHandler<NativeGreeting, string>
{
    public ValueTask<string> HandleAsync(NativeGreeting query, CancellationToken ct) => new($"Hello, {query.Name}.");
}

/// <summary>Marks requests that must be audited.</summary>
public interface IAudited
{
}

// Behaviors, written as in a MediatR 12 code base.

public sealed class LoggingBehavior<TRequest, TResponse>(ShopLog log) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        log.Add($"logging:before:{typeof(TRequest).Name}");
        var response = await next();
        log.Add($"logging:after:{typeof(TRequest).Name}");
        return response;
    }
}

public sealed class TimingBehavior<TRequest, TResponse>(ShopLog log) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        log.Add("timing:before");
        var response = await next(cancellationToken);
        log.Add("timing:after");
        return response;
    }
}

/// <summary>Applies to requests that implement IAudited; the constraint keeps it off every other request.</summary>
public sealed class AuditBehavior<TRequest, TResponse>(ShopLog log) : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IAudited
{
    public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        log.Add("audit");
        return next();
    }
}

/// <summary>A behavior for one request type: answers a cached product without calling the handler.</summary>
public sealed class CachedProductBehavior : IPipelineBehavior<GetProduct, Product?>
{
    public Task<Product?> Handle(GetProduct request, RequestHandlerDelegate<Product?> next, CancellationToken cancellationToken) =>
        request.Sku == "CACHED"
            ? Task.FromResult<Product?>(new Product("CACHED", "From cache", 1m))
            : next();
}

public sealed class RejectOrdersBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken) =>
        request is PlaceOrder
            ? throw new InvalidOperationException("Orders are closed.")
            : next();
}

public sealed class TokenBox
{
    public CancellationToken Value { get; set; }
}

/// <summary>Continues with a different token, which MediatR 13 allows through next(token).</summary>
public sealed class ReplaceTokenBehavior(TokenBox box) : IPipelineBehavior<WhichToken, CancellationToken>
{
    public Task<CancellationToken> Handle(WhichToken request, RequestHandlerDelegate<CancellationToken> next, CancellationToken cancellationToken) =>
        next(box.Value);
}

/// <summary>Identifies the DI scope a handler runs in, so a test can tell whether handlers shared one.</summary>
public sealed class ScopeMarker
{
    public Guid Id { get; } = Guid.NewGuid();
}

public sealed record StockLevelChanged(string Sku) : INotification;

public sealed class UpdateStorefrontOnStockLevelChanged(ShopLog log, ScopeMarker scope) : INotificationHandler<StockLevelChanged>
{
    public Task Handle(StockLevelChanged notification, CancellationToken cancellationToken)
    {
        log.Add($"scope:{scope.Id}");
        return Task.CompletedTask;
    }
}

public sealed class UpdateWarehouseOnStockLevelChanged(ShopLog log, ScopeMarker scope) : INotificationHandler<StockLevelChanged>
{
    public Task Handle(StockLevelChanged notification, CancellationToken cancellationToken)
    {
        log.Add($"scope:{scope.Id}");
        return Task.CompletedTask;
    }
}

// The MediatR generic-request shape: one handler class for a family of requests. Sinew closes it over the closed request
// types written in this project (here, in EntityRequests), so no run-time type construction is needed.
public interface IShopEntity
{
    string Id { get; }
}

public sealed record Warehouse(string Id) : IShopEntity;

public sealed record Supplier(string Id) : IShopEntity;

public sealed record DescribeEntity<T>(string Id) : IRequest<string>
    where T : IShopEntity;

public sealed class DescribeEntityHandler<T> : IRequestHandler<DescribeEntity<T>, string>
    where T : IShopEntity
{
    public Task<string> Handle(DescribeEntity<T> request, CancellationToken cancellationToken) =>
        Task.FromResult($"{typeof(T).Name}:{request.Id}");
}

public static class EntityRequests
{
    public static DescribeEntity<Warehouse> ForWarehouse(string id) => new(id);

    public static DescribeEntity<Supplier> ForSupplier(string id) => new(id);
}
