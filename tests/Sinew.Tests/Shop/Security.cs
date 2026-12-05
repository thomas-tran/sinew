using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tests.Shop;

/// <summary>Callable by everyone; the authorizer decides per resource, so strangers learn nothing about other people orders.</summary>
[Access(Callers = CallerKinds.All)]
public sealed record GetOrderStatus(Guid OrderId) : IQuery<string>;

public sealed class GetOrderStatusHandler(CallLog log) : IQueryHandler<GetOrderStatus, string>
{
    public ValueTask<string> HandleAsync(GetOrderStatus query, CancellationToken ct)
    {
        log.Add("handler");
        return new("packed");
    }
}

public sealed class OwnOrdersOnly(CallLog log) : IResourceAuthorizer<GetOrderStatus>
{
    public static readonly Guid OwnedOrder = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    public static readonly Guid ForbiddenOrder = Guid.Parse("00000000-0000-0000-0000-0000000000f0");

    public ValueTask<AuthorizationOutcome> AuthorizeAsync(GetOrderStatus message, ICallerContext caller, CancellationToken ct)
    {
        log.Add("authorizer");
        return new(message.OrderId == OwnedOrder ? AuthorizationOutcome.Allow
            : message.OrderId == ForbiddenOrder ? AuthorizationOutcome.Deny
            : AuthorizationOutcome.NotFound);
    }
}

/// <summary>Reachable only by workloads, to check that caller kinds are enforced without a policy.</summary>
[Access(Callers = CallerKinds.Workload)]
public sealed record SyncInventory(string Sku) : ICommand;

public sealed class SyncInventoryHandler(CallLog log) : ICommandHandler<SyncInventory>
{
    public ValueTask HandleAsync(SyncInventory command, CancellationToken ct)
    {
        log.Add("handler");
        return default;
    }
}
