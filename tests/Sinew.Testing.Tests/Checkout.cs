using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Testing.Tests;

public sealed record OrderReceipt(Guid OrderId);

public sealed record OrderPlaced(Guid OrderId) : IEvent;

public sealed record ReserveStock(Guid OrderId) : ICommand;

[Access(Policy = "Orders.Place", Callers = CallerKinds.User)]
public sealed record PlaceOrder(Guid CartId) : ICommand<OrderReceipt>;

/// <summary>Dispatches a nested command and publishes an event, so tests can see what handlers do through the dispatcher.</summary>
public sealed class PlaceOrderHandler(IDispatcher dispatcher) : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
    {
        await dispatcher.SendAsync(new ReserveStock(command.CartId), ct);
        await dispatcher.PublishAsync(new OrderPlaced(command.CartId), ct);
        return new OrderReceipt(command.CartId);
    }
}

public sealed class ReserveStockHandler : ICommandHandler<ReserveStock>
{
    public ValueTask HandleAsync(ReserveStock command, CancellationToken ct) => default;
}

public sealed record GetProduct(string Sku) : IQuery<string>;

public sealed class GetProductHandler : IQueryHandler<GetProduct, string>
{
    public ValueTask<string> HandleAsync(GetProduct query, CancellationToken ct) => new("Kettle " + query.Sku);
}

public sealed class AllowOrdersPolicy : IAccessPolicyEvaluator
{
    public ValueTask<AccessDecision> EvaluateAsync(string policy, ICallerContext caller, CancellationToken ct) =>
        new(policy == "Orders.Place" ? AccessDecision.Allow : AccessDecision.Deny("unknown-policy"));
}

/// <summary>Returns the id of the caller it runs as, so tests can see which caller a call used.</summary>
[Access(Callers = CallerKinds.All)]
public sealed record WhoAmI : IQuery<string?>;

public sealed class WhoAmIHandler(ICallerContext caller) : IQueryHandler<WhoAmI, string?>
{
    public ValueTask<string?> HandleAsync(WhoAmI query, CancellationToken ct) => new(caller.UserId);
}

/// <summary>A stream of SKUs in a category, to show streams through the fake and the host.</summary>
public sealed record ListSkus(string Category) : IStreamQuery<string>;

public sealed class ListSkusHandler : IStreamQueryHandler<ListSkus, string>
{
    public async System.Collections.Generic.IAsyncEnumerable<string> HandleAsync(
        ListSkus query,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        yield return query.Category + "-1";
        yield return query.Category + "-2";
    }
}
