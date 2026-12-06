using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Sinew;

namespace DocSamples.Events;

/// <summary>Records which handler ran, in the order it ran.</summary>
public sealed class HandlerLog
{
    private readonly List<string> _entries = [];
    private readonly object _gate = new();

    public IReadOnlyList<string> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    public void Add(string entry)
    {
        lock (_gate)
        {
            _entries.Add(entry);
        }
    }
}

// #region quick-start
public sealed record CartAbandoned(Guid CartId, Guid CustomerId) : IEvent;

public sealed class CartReminders
{
    private readonly ConcurrentQueue<Guid> _carts = new();

    public IReadOnlyCollection<Guid> Carts => _carts;

    public void Add(Guid cartId) => _carts.Enqueue(cartId);
}

// Other parts of the Cart service react in the same call
public sealed class QueueCartReminder(CartReminders reminders) : IEventHandler<CartAbandoned>
{
    public ValueTask HandleAsync(CartAbandoned evt, CancellationToken ct)
    {
        reminders.Add(evt.CartId);
        return default;
    }
}

public sealed record AbandonCart(Guid CartId, Guid CustomerId) : ICommand;

public sealed class AbandonCartHandler(IDispatcher dispatcher) : ICommandHandler<AbandonCart>
{
    public async ValueTask HandleAsync(AbandonCart command, CancellationToken ct) =>
        await dispatcher.PublishAsync(new CartAbandoned(command.CartId, command.CustomerId), ct);
}

// #endregion quick-start

// #region sequential
public sealed record CartItemAdded(Guid CartId, string Sku, int Quantity) : IEvent;

public sealed record CartTotalsChanged(Guid CartId, decimal Total) : IEvent;

public sealed class CartTotals
{
    private readonly ConcurrentDictionary<Guid, decimal> _totals = new();

    public decimal Of(Guid cartId) => _totals.GetValueOrDefault(cartId);

    public void Add(Guid cartId, decimal amount) => _totals.AddOrUpdate(cartId, amount, (_, current) => current + amount);
}

public sealed class RecalculateCartTotals(CartTotals totals, HandlerLog log, IDispatcher dispatcher) : IEventHandler<CartItemAdded>
{
    private const decimal UnitPrice = 10m;

    public async ValueTask HandleAsync(CartItemAdded evt, CancellationToken ct)
    {
        log.Add(nameof(RecalculateCartTotals));
        totals.Add(evt.CartId, evt.Quantity * UnitPrice);

        // A handler may publish further events: they run in the same scope, with the same caller
        await dispatcher.PublishAsync(new CartTotalsChanged(evt.CartId, totals.Of(evt.CartId)), ct);
    }
}

// Both handlers receive CartItemAdded. Sequential handlers run in full type name order: Recalculate... then Record...
public sealed class RecordCartActivity(HandlerLog log) : IEventHandler<CartItemAdded>
{
    public ValueTask HandleAsync(CartItemAdded evt, CancellationToken ct)
    {
        log.Add(nameof(RecordCartActivity));
        return default;
    }
}
// #endregion sequential

// #region parallel
[PublishStrategy(PublishStrategy.Parallel)]
public sealed record ProductPageRendered(string Sku, string? UserId) : IEvent;

public sealed class RecommendationCache
{
    private readonly ConcurrentDictionary<string, bool> _warm = new(StringComparer.Ordinal);

    public bool IsWarm(string sku) => _warm.ContainsKey(sku);

    public ValueTask WarmAsync(string sku, CancellationToken ct)
    {
        _warm[sku] = true;
        return default;
    }
}

public sealed class RecentlyViewedStore
{
    private readonly ConcurrentQueue<(string UserId, string Sku)> _views = new();

    public IReadOnlyCollection<(string UserId, string Sku)> Views => _views;

    public ValueTask AddAsync(string userId, string sku, CancellationToken ct)
    {
        _views.Enqueue((userId, sku));
        return default;
    }
}

public sealed class WarmRecommendations(RecommendationCache cache) : IEventHandler<ProductPageRendered>
{
    public ValueTask HandleAsync(ProductPageRendered evt, CancellationToken ct) => cache.WarmAsync(evt.Sku, ct);
}

public sealed class TrackRecentlyViewed(RecentlyViewedStore store) : IEventHandler<ProductPageRendered>
{
    public ValueTask HandleAsync(ProductPageRendered evt, CancellationToken ct) =>
        evt.UserId is { } user ? store.AddAsync(user, evt.Sku, ct) : ValueTask.CompletedTask;
}
// #endregion parallel

// #region parallel-failure
[PublishStrategy(PublishStrategy.Parallel)]
public sealed record PriceChanged(string Sku, decimal Price) : IEvent;

public sealed class SyncPriceToMarketplace : IEventHandler<PriceChanged>
{
    public ValueTask HandleAsync(PriceChanged evt, CancellationToken ct) =>
        throw new InvalidOperationException("The marketplace API is down.");
}

public sealed class RefreshPriceLabels(HandlerLog log) : IEventHandler<PriceChanged>
{
    public ValueTask HandleAsync(PriceChanged evt, CancellationToken ct)
    {
        log.Add(nameof(RefreshPriceLabels));
        return default;
    }
}
// #endregion parallel-failure

// #region sequential-failure
public sealed record StockAdjusted(string Sku, int Delta) : IEvent;

public sealed class AdjustWarehouseCount : IEventHandler<StockAdjusted>
{
    public ValueTask HandleAsync(StockAdjusted evt, CancellationToken ct) =>
        throw new InvalidOperationException("The warehouse system rejected the adjustment.");
}

public sealed class UpdateStockDashboard(HandlerLog log) : IEventHandler<StockAdjusted>
{
    public ValueTask HandleAsync(StockAdjusted evt, CancellationToken ct)
    {
        log.Add(nameof(UpdateStockDashboard));
        return default;
    }
}
// #endregion sequential-failure

// #region restricted
[Access(Callers = CallerKinds.Service)]
public sealed record RefundIssued(Guid OrderId, decimal Amount) : IEvent;

public sealed class NotifyCustomerOfRefund(HandlerLog log) : IEventHandler<RefundIssued>
{
    public ValueTask HandleAsync(RefundIssued evt, CancellationToken ct)
    {
        log.Add(nameof(NotifyCustomerOfRefund));
        return default;
    }
}
// #endregion restricted

// #region no-handlers
/// <summary>Nothing handles this yet; publishing it is still valid.</summary>
public sealed record ProductViewed(string Sku) : IEvent;
// #endregion no-handlers
