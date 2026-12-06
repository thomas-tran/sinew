using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DocSamples.Middleware;
using Sinew;

// #region apply-behavior
// Every route whose message is in DocSamples.Middleware gets timing and tenant auditing
[assembly: ApplyBehavior(typeof(Timing<,>), Order = 100, Namespace = "DocSamples.Middleware")]
[assembly: ApplyBehavior(typeof(TenantAudit<,>), Order = 200, Namespace = "DocSamples.Middleware")]
// #endregion apply-behavior

namespace DocSamples.Middleware;

public sealed record Product(string Sku, string Name, decimal Price);

public sealed record OrderReceipt(Guid OrderId, decimal Total);

public enum OrderStatus
{
    Placed,
    Shipped,
    Cancelled,
}

/// <summary>Order statuses by order ID.</summary>
public sealed class OrderBook
{
    private readonly ConcurrentDictionary<Guid, OrderStatus> _status = new();
    private int _cancellations;

    public int Cancellations => Volatile.Read(ref _cancellations);

    public void RecordCancellation(Guid orderId)
    {
        Interlocked.Increment(ref _cancellations);
        Set(orderId, OrderStatus.Cancelled);
    }

    public OrderStatus? StatusOf(Guid orderId) => _status.TryGetValue(orderId, out var status) ? status : null;

    public void Set(Guid orderId, OrderStatus status) => _status[orderId] = status;
}

/// <summary>Collects what the middleware did, in order, so a test can read the pipeline back.</summary>
public sealed class PipelineTrace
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

// #region timing
public sealed class TimingLog
{
    private readonly ConcurrentQueue<(string Message, TimeSpan Elapsed)> _entries = new();

    public IReadOnlyCollection<(string Message, TimeSpan Elapsed)> Entries => _entries;

    public void Add(string message, TimeSpan elapsed) => _entries.Enqueue((message, elapsed));
}

public sealed class Timing<TMessage, TResult>(TimeProvider clock, TimingLog log, PipelineTrace trace)
    : IBehavior<TMessage, TResult>
    where TMessage : IMessage
{
    public async ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        trace.Add("timing:enter");
        try
        {
            return await next.InvokeAsync(message, ct);
        }
        finally
        {
            log.Add(typeof(TMessage).Name, clock.GetElapsedTime(started));
            trace.Add("timing:exit");
        }
    }
}
// #endregion timing

public sealed class TenantAudit<TMessage, TResult>(ICallerContext caller, PipelineTrace trace)
    : IBehavior<TMessage, TResult>
    where TMessage : IMessage
{
    public async ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct)
    {
        trace.Add($"tenant-audit:enter:{caller.Tenant ?? "none"}");
        var result = await next.InvokeAsync(message, ct);
        trace.Add("tenant-audit:exit");
        return result;
    }
}

// #region response-cache
public interface ICacheableQuery : IMessage
{
    string CacheKey { get; }

    TimeSpan CacheFor { get; }
}

[Use(typeof(ResponseCache<,>))]
public sealed record GetProduct(string Sku) : IQuery<Product?>, ICacheableQuery
{
    public string CacheKey => $"product:{Sku}";

    public TimeSpan CacheFor => TimeSpan.FromMinutes(5);
}

/// <summary>An in-process cache. A real service would use HybridCache or a distributed cache.</summary>
public sealed class ResponseCacheStore
{
    public ConcurrentDictionary<string, (object? Value, DateTimeOffset Expires)> Entries { get; } = new();
}

// Woven only into routes whose message implements ICacheableQuery
public sealed class ResponseCache<TMessage, TResult>(ResponseCacheStore store, TimeProvider clock)
    : IBehavior<TMessage, TResult>
    where TMessage : ICacheableQuery
{
    public async ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct)
    {
        if (store.Entries.TryGetValue(message.CacheKey, out var hit) && hit.Expires > clock.GetUtcNow())
        {
            return (TResult)hit.Value!;
        }

        var result = await next.InvokeAsync(message, ct);
        store.Entries[message.CacheKey] = (result, clock.GetUtcNow() + message.CacheFor);
        return result;
    }
}

public sealed class Catalogue
{
    private int _reads;

    public int Reads => Volatile.Read(ref _reads);

    public Product? Find(string sku)
    {
        Interlocked.Increment(ref _reads);
        return sku == "LAMP-01" ? new Product("LAMP-01", "Desk lamp", 29.99m) : null;
    }
}

public sealed class GetProductHandler(Catalogue catalogue) : IQueryHandler<GetProduct, Product?>
{
    public ValueTask<Product?> HandleAsync(GetProduct query, CancellationToken ct) => new(catalogue.Find(query.Sku));
}
// #endregion response-cache

// #region fraud-check
public interface IHasOrderTotal : IMessage
{
    decimal Total { get; }
}

public sealed class FraudRules
{
    public bool Enabled { get; set; } = true;

    public decimal ManualReviewAbove { get; set; } = 5_000m;
}

[Use(typeof(FraudCheck<,>), Order = 300)]
public sealed record PlaceOrder(Guid CartId, decimal Total) : ICommand<OrderReceipt>, IHasOrderTotal;

public sealed class PlaceOrderHandler(OrderBook orders) : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
    {
        var receipt = new OrderReceipt(Guid.CreateVersion7(), command.Total);
        orders.Set(receipt.OrderId, OrderStatus.Placed);
        return new(receipt);
    }
}

// What a behavior does can depend on runtime state; which routes have it is fixed at build time
public sealed class FraudCheck<TMessage, TResult>(FraudRules rules, PipelineTrace trace)
    : IBehavior<TMessage, TResult>
    where TMessage : IHasOrderTotal
{
    public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct)
    {
        trace.Add("fraud-check");
        if (rules.Enabled && message.Total > rules.ManualReviewAbove)
        {
            throw new DispatchFailedException(
                new DispatchProblem(FailureKind.Denied, "fraud-suspected", "The order needs a manual review."));
        }

        return next.InvokeAsync(message, ct);
    }
}
// #endregion fraud-check

// #region cancel-hooks
public sealed record CancelOrder(Guid OrderId) : ICommand;

public sealed class CancelOrderHandler(OrderBook orders) : ICommandHandler<CancelOrder>
{
    public ValueTask HandleAsync(CancelOrder command, CancellationToken ct)
    {
        orders.RecordCancellation(command.OrderId);
        return default;
    }
}

public sealed class OnlyCancelUnshippedOrders(OrderBook orders) : IBeforeHandler<CancelOrder>
{
    public ValueTask<HookResult> BeforeAsync(CancelOrder cmd, CancellationToken ct) =>
        new(orders.StatusOf(cmd.OrderId) switch
        {
            null => HookResult.NotFound($"Order {cmd.OrderId}"),
            OrderStatus.Shipped => HookResult.Invalid("Shipped orders are returned, not cancelled"),
            _ => HookResult.Continue,
        });
}

// Hooks of one kind run in full type name order, so this one runs second
public sealed class SkipAlreadyCancelled(OrderBook orders) : IBeforeHandler<CancelOrder>
{
    public ValueTask<HookResult> BeforeAsync(CancelOrder cmd, CancellationToken ct) =>
        new(orders.StatusOf(cmd.OrderId) == OrderStatus.Cancelled
            ? HookResult.Stop(null)        // already done: succeed without running the handler
            : HookResult.Continue);
}
// #endregion cancel-hooks

// #region after-hook
public sealed record AuditEntry(string Message, Guid OrderId, string? UserId);

public sealed class AuditLog
{
    private readonly ConcurrentQueue<AuditEntry> _entries = new();

    public IReadOnlyCollection<AuditEntry> Entries => _entries;

    public void Add(AuditEntry entry) => _entries.Enqueue(entry);
}

public sealed class WriteAuditRecord(AuditLog audit, ICallerContext caller) : IAfterHandler<PlaceOrder, OrderReceipt>
{
    public ValueTask AfterAsync(PlaceOrder message, OrderReceipt result, CancellationToken ct)
    {
        audit.Add(new AuditEntry(nameof(PlaceOrder), result.OrderId, caller.UserId));
        return default;
    }
}
// #endregion after-hook

// #region finally-hook
public sealed record BookCourier(Guid OrderId, string Carrier) : ICommand;

public sealed class BookCourierHandler : ICommandHandler<BookCourier>
{
    public ValueTask HandleAsync(BookCourier command, CancellationToken ct) =>
        command.Carrier == "offline"
            ? throw new InvalidOperationException("The carrier API is offline.")
            : default;
}

public sealed class CourierOutcomes
{
    private readonly ConcurrentQueue<string> _entries = new();

    public IReadOnlyCollection<string> Entries => _entries;

    public void Add(string entry) => _entries.Enqueue(entry);
}

public sealed class RecordCourierOutcome(CourierOutcomes outcomes) : IFinallyHandler<BookCourier>
{
    public ValueTask FinallyAsync(BookCourier cmd, Exception? exception, CancellationToken ct)
    {
        outcomes.Add($"{cmd.Carrier}:{exception?.GetType().Name ?? "ok"}");
        return default;
    }
}
// #endregion finally-hook
