using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediatR;

// This file is MediatR 12.5.0 code, unchanged: it compiles against the MediatR package and against Sinew.Compat.MediatR.
namespace Shop;

public sealed record Product(string Sku, string Name, decimal Price);

public sealed record OrderReceipt(Guid OrderId, decimal Total);

public sealed class Catalogue
{
    private readonly Dictionary<string, Product> _products = new(StringComparer.Ordinal)
    {
        ["SKU-1"] = new("SKU-1", "Espresso machine", 249.00m),
    };

    public Product? Find(string sku) => _products.GetValueOrDefault(sku);
}

// #region request-handler
public sealed record GetProduct(string Sku) : IRequest<Product?>;

public sealed class GetProductHandler(Catalogue catalogue) : IRequestHandler<GetProduct, Product?>
{
    public Task<Product?> Handle(GetProduct request, CancellationToken cancellationToken) =>
        Task.FromResult(catalogue.Find(request.Sku));
}
// #endregion request-handler

/// <summary>A request the validation behavior checks before the handler runs.</summary>
public interface IValidatable
{
    string? Validate();
}

public sealed record PlaceOrder(string Sku, int Quantity) : IRequest<OrderReceipt>, IValidatable
{
    public string? Validate() => Quantity > 0 ? null : "Quantity must be at least 1.";
}

public sealed class PlaceOrderHandler(Catalogue catalogue, IPublisher publisher) : IRequestHandler<PlaceOrder, OrderReceipt>
{
    public async Task<OrderReceipt> Handle(PlaceOrder request, CancellationToken cancellationToken)
    {
        var product = catalogue.Find(request.Sku)
            ?? throw new InvalidOperationException($"No product with SKU {request.Sku}.");

        var orderId = Guid.NewGuid();
        await publisher.Publish(new OrderPlaced(orderId, request.Sku, request.Quantity), cancellationToken);
        return new OrderReceipt(orderId, product.Price * request.Quantity);
    }
}

/// <summary>A request with no response.</summary>
public sealed record CancelOrder(Guid OrderId) : IRequest;

public sealed class CancelOrderHandler : IRequestHandler<CancelOrder>
{
    public Task Handle(CancelOrder request, CancellationToken cancellationToken)
    {
        Console.WriteLine($"  Order {request.OrderId} cancelled.");
        return Task.CompletedTask;
    }
}

// #region notification
public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity) : INotification;

public sealed class ReserveStockOnOrderPlaced : INotificationHandler<OrderPlaced>
{
    public Task Handle(OrderPlaced notification, CancellationToken cancellationToken)
    {
        Console.WriteLine($"  Reserved {notification.Quantity} x {notification.Sku} for order {notification.OrderId}.");
        return Task.CompletedTask;
    }
}

// #endregion notification

public sealed class SendOrderConfirmationEmail : INotificationHandler<OrderPlaced>
{
    public Task Handle(OrderPlaced notification, CancellationToken cancellationToken)
    {
        Console.WriteLine($"  Confirmation email queued for order {notification.OrderId}.");
        return Task.CompletedTask;
    }
}

// #region behavior
public sealed class LoggingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        Console.WriteLine($"  [log] Handling {typeof(TRequest).Name}");
        var response = await next();
        Console.WriteLine($"  [log] Handled {typeof(TRequest).Name}");
        return response;
    }
}

// #endregion behavior

public sealed class ValidationBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IValidatable
{
    public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken) =>
        request.Validate() is { } problem
            ? throw new ArgumentException(problem, nameof(request))
            : next();
}
