using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew;

namespace DocSamples.Handlers;

public sealed record Product(string Sku, string Name, decimal Price);

public sealed record CartLine(string Sku, int Quantity, decimal UnitPrice);

public sealed record OrderReceipt(Guid OrderId, decimal Total);

public sealed class Catalogue
{
    private readonly Dictionary<string, Product> _products = new(StringComparer.Ordinal)
    {
        ["LAMP-01"] = new("LAMP-01", "Desk lamp", 29.99m),
        ["KETTLE-02"] = new("KETTLE-02", "Kettle", 49.00m),
    };

    public Product? Find(string sku) => _products.GetValueOrDefault(sku);
}

/// <summary>Carts by ID. Thread-safe: one instance is shared by every request.</summary>
public sealed class CartStore
{
    private readonly Dictionary<Guid, List<CartLine>> _carts = [];
    private readonly object _gate = new();

    public void Add(Guid cartId, CartLine line)
    {
        lock (_gate)
        {
            if (!_carts.TryGetValue(cartId, out var lines))
            {
                lines = [];
                _carts[cartId] = lines;
            }

            lines.Add(line);
        }
    }

    public IReadOnlyList<CartLine>? Get(Guid cartId)
    {
        lock (_gate)
        {
            return _carts.TryGetValue(cartId, out var lines) ? [.. lines] : null;
        }
    }
}

public sealed class Inventory
{
    private readonly Dictionary<string, int> _available = new(StringComparer.Ordinal)
    {
        ["LAMP-01"] = 10,
        ["KETTLE-02"] = 1,
    };

    private readonly object _gate = new();

    public int Available(string sku)
    {
        lock (_gate)
        {
            return _available.GetValueOrDefault(sku);
        }
    }

    public int CountAtOrBelow(int threshold)
    {
        lock (_gate)
        {
            return _available.Values.Count(v => v <= threshold);
        }
    }

    public bool TryReserve(string sku, int quantity)
    {
        lock (_gate)
        {
            var available = _available.GetValueOrDefault(sku);
            if (available < quantity)
            {
                return false;
            }

            _available[sku] = available - quantity;
            return true;
        }
    }
}

// #region quick-start
public sealed record GetProduct(string Sku) : IQuery<Product?>;

public sealed class GetProductHandler(Catalogue catalogue) : IQueryHandler<GetProduct, Product?>
{
    public ValueTask<Product?> HandleAsync(GetProduct query, CancellationToken ct) => new(catalogue.Find(query.Sku));
}
// #endregion quick-start

// #region quick-start-caller
public sealed class ProductPage(IDispatcher dispatcher)
{
    public ValueTask<Product?> Load(string sku, CancellationToken ct) =>
        dispatcher.SendAsync(new GetProduct(sku), ct);
}
// #endregion quick-start-caller

// #region quick-start-registration
public static class Registration
{
    public static IServiceCollection AddShop(this IServiceCollection services) =>
        services
            .AddSingleton<Catalogue>()
            .AddSingleton<CartStore>()
            .AddSingleton<Inventory>()
            .AddSingleton<OrderTimeline>()
            .AddSinew()
            .AddDocSamplesModule();   // generated: one Add{Name}Module() per project that has handlers
}
// #endregion quick-start-registration

// #region add-to-cart
public sealed record AddToCart(Guid CartId, string Sku, int Quantity) : ICommand;

public sealed class AddToCartHandler(Catalogue catalogue, CartStore carts) : ICommandHandler<AddToCart>
{
    public ValueTask HandleAsync(AddToCart command, CancellationToken ct)
    {
        var product = catalogue.Find(command.Sku)
            ?? throw new DispatchFailedException(
                new DispatchProblem(FailureKind.NotFound, "unknown-sku", $"No product with SKU {command.Sku}."));

        carts.Add(command.CartId, new CartLine(product.Sku, command.Quantity, product.Price));
        return default;
    }
}
// #endregion add-to-cart

public interface IOrderEvent : IEvent
{
    Guid OrderId { get; }
}

// #region place-order
public sealed record PlaceOrder(Guid CartId) : ICommand<OrderReceipt>;

public sealed record OrderPlaced(Guid OrderId, string CustomerId, IReadOnlyList<CartLine> Lines, decimal Total) : IOrderEvent;

public sealed class PlaceOrderHandler(CartStore carts, ICallerContext caller, IDispatcher dispatcher)
    : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
    {
        var lines = carts.Get(command.CartId)
            ?? throw new DispatchFailedException(
                new DispatchProblem(FailureKind.NotFound, "unknown-cart", $"No cart {command.CartId}."));

        var order = new OrderReceipt(Guid.CreateVersion7(), lines.Sum(l => l.Quantity * l.UnitPrice));
        await dispatcher.PublishAsync(new OrderPlaced(order.OrderId, caller.UserId ?? "system", lines, order.Total), ct);
        return order;
    }
}
// #endregion place-order

// #region reserve-stock
public sealed record StockReserved(Guid OrderId) : IEvent;

public sealed record StockReservationFailed(Guid OrderId, string Sku) : IEvent;

public sealed class ReserveStock(Inventory inventory, IDispatcher dispatcher) : IEventHandler<OrderPlaced>
{
    public async ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        foreach (var line in evt.Lines)
        {
            if (!inventory.TryReserve(line.Sku, line.Quantity))
            {
                await dispatcher.PublishAsync(new StockReservationFailed(evt.OrderId, line.Sku), ct);
                return;
            }
        }

        await dispatcher.PublishAsync(new StockReserved(evt.OrderId), ct);
    }
}
// #endregion reserve-stock

// #region nightly-job
public sealed record AuditStockLevels(int Threshold) : ICommand<int>;

public sealed class AuditStockLevelsHandler(Inventory inventory) : ICommandHandler<AuditStockLevels, int>
{
    public ValueTask<int> HandleAsync(AuditStockLevels command, CancellationToken ct) =>
        new(inventory.CountAtOrBelow(command.Threshold));
}

public sealed class NightlyStockAudit(IServiceScopeFactory scopes)
{
    public async Task<int> RunAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("nightly-stock-audit"));
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
        return await dispatcher.SendAsync(new AuditStockLevels(Threshold: 1), ct);
    }
}
// #endregion nightly-job

public sealed record OrderCancelled(Guid OrderId) : IOrderEvent;

public sealed record OrderShipped(Guid OrderId) : IOrderEvent;

public sealed record TimelineEntry(Guid OrderId, string Event, DateTimeOffset At);

public sealed class OrderTimeline
{
    private readonly List<TimelineEntry> _entries = [];
    private readonly object _gate = new();

    public IReadOnlyList<TimelineEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    public void Add(TimelineEntry entry)
    {
        lock (_gate)
        {
            _entries.Add(entry);
        }
    }
}

// #region polymorphic
// One handler for OrderPlaced, OrderCancelled and OrderShipped: each concrete event that implements IOrderEvent
public sealed class OrderTimelineProjection(OrderTimeline timeline, TimeProvider clock) : IEventHandler<IOrderEvent>
{
    public ValueTask HandleAsync(IOrderEvent evt, CancellationToken ct)
    {
        timeline.Add(new TimelineEntry(evt.OrderId, evt.GetType().Name, clock.GetUtcNow()));
        return default;
    }
}
// #endregion polymorphic
