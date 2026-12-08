using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tests.Shop;

/// <summary>An integration event with a local handler on purpose: publishing it must not run the handler inline.</summary>
public sealed record OrderShipped(Guid OrderId) : IIntegrationEvent;

public sealed class NotifyOnOrderShipped(CallLog log) : IEventHandler<OrderShipped>
{
    public ValueTask HandleAsync(OrderShipped evt, CancellationToken ct)
    {
        log.Add("local-handler");
        return default;
    }
}
