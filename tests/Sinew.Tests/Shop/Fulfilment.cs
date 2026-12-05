using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tests.Shop;

/// <summary>Exercises every hook: the before hook decides from the order ID, so tests pick the branch with the ID.</summary>
public sealed record ShipOrder(string OrderId) : ICommand<string>;

public sealed class ShipOrderHandler(CallLog log) : ICommandHandler<ShipOrder, string>
{
    public ValueTask<string> HandleAsync(ShipOrder command, CancellationToken ct)
    {
        log.Add("handler");
        return new("shipped:" + command.OrderId);
    }
}

public sealed class ShipOrderGuard(CallLog log) : IBeforeHandler<ShipOrder>
{
    public ValueTask<HookResult> BeforeAsync(ShipOrder message, CancellationToken ct)
    {
        log.Add("before");
        return new(message.OrderId switch
        {
            "stop" => HookResult.Stop("already-shipped"),
            "missing" => HookResult.NotFound("Order does not exist."),
            "invalid" => HookResult.Invalid("Order is not packed."),
            "forbidden" => HookResult.Forbidden("Order belongs to someone else."),
            _ => HookResult.Continue,
        });
    }
}

public sealed class ShipOrderAudit(CallLog log) : IAfterHandler<ShipOrder, string>
{
    public ValueTask AfterAsync(ShipOrder message, string result, CancellationToken ct)
    {
        log.Add("after:" + result);
        return default;
    }
}

public sealed class ShipOrderCleanup(CallLog log) : IFinallyHandler<ShipOrder>
{
    public ValueTask FinallyAsync(ShipOrder message, Exception? exception, CancellationToken ct)
    {
        log.Add("finally:" + (exception?.GetType().Name ?? "none"));
        return default;
    }
}

public sealed class ShipOrderFailingCleanup : IFinallyHandler<ShipOrder>
{
    public ValueTask FinallyAsync(ShipOrder message, Exception? exception, CancellationToken ct) =>
        throw new InvalidOperationException("cleanup failed");
}

/// <summary>A command with no result and a before hook that can stop it: the hook has no value to return.</summary>
public sealed record HoldShipment(string OrderId) : ICommand;

public sealed class HoldShipmentHandler(CallLog log) : ICommandHandler<HoldShipment>
{
    public ValueTask HandleAsync(HoldShipment command, CancellationToken ct)
    {
        log.Add("hold-handler");
        return default;
    }
}

public sealed class HoldShipmentGuard : IBeforeHandler<HoldShipment>
{
    public ValueTask<HookResult> BeforeAsync(HoldShipment message, CancellationToken ct) =>
        new(message.OrderId == "already-held" ? HookResult.Stop(null) : HookResult.Continue);
}
