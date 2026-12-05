using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tests.Shop;

public sealed record OrderPlaced(Guid OrderId) : IEvent;

public sealed class ReserveStockOnOrderPlaced(CallLog log) : IEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        log.Add("reserve-stock");
        return default;
    }
}

public sealed class EmailOnOrderPlaced(CallLog log) : IEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        log.Add("email");
        return default;
    }
}

/// <summary>Handlers of events nobody handles are valid; this event has none on purpose.</summary>
public sealed record ProductViewed(string Sku) : IEvent;

public interface IOrderEvent : IEvent
{
    Guid OrderId { get; }
}

public sealed record OrderCancelled(Guid OrderId) : IOrderEvent;

public sealed class AuditOrderEvents(CallLog log) : IEventHandler<IOrderEvent>
{
    public ValueTask HandleAsync(IOrderEvent evt, CancellationToken ct)
    {
        log.Add("audit-order-event:" + evt.GetType().Name);
        return default;
    }
}

[PublishStrategy(PublishStrategy.Parallel)]
public sealed record StockChanged(string Sku) : IEvent;

public sealed class UpdateSearchIndex(CallLog log, ICallerContext caller) : IEventHandler<StockChanged>
{
    public async ValueTask HandleAsync(StockChanged evt, CancellationToken ct)
    {
        await Task.Yield();
        log.Add("search-index:" + caller.UserId);
    }
}

public sealed class InvalidatePriceCache(CallLog log) : IEventHandler<StockChanged>
{
    public async ValueTask HandleAsync(StockChanged evt, CancellationToken ct)
    {
        await Task.Yield();
        log.Add("price-cache");
    }
}

public sealed record PriceChanged(string Sku) : IEvent;

public sealed class FailingPriceHandlerA : IEventHandler<PriceChanged>
{
    public ValueTask HandleAsync(PriceChanged evt, CancellationToken ct) =>
        throw new InvalidOperationException("A failed");
}

public sealed class PriceHandlerB(CallLog log) : IEventHandler<PriceChanged>
{
    public ValueTask HandleAsync(PriceChanged evt, CancellationToken ct)
    {
        log.Add("price-b");
        return default;
    }
}

[Access(Callers = CallerKinds.Service)]
public sealed record RefundIssued(Guid OrderId) : IEvent;

public sealed class NotifyCustomerOfRefund(CallLog log) : IEventHandler<RefundIssued>
{
    public ValueTask HandleAsync(RefundIssued evt, CancellationToken ct)
    {
        log.Add("refund-notice");
        return default;
    }
}

[Access(Policy = "Refunds.Publish", Callers = CallerKinds.All)]
public sealed record RefundAudited(Guid OrderId) : IEvent;

public sealed class RecordRefundAudit(CallLog log) : IEventHandler<RefundAudited>
{
    public ValueTask HandleAsync(RefundAudited evt, CancellationToken ct)
    {
        log.Add("refund-audit");
        return default;
    }
}
