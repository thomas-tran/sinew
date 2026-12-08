using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tool.Tests;

// The routes of this test assembly are what the tool reads back from metadata in the tests.

public sealed record OrderReceipt(Guid OrderId);

[Access(Policy = "Orders.Place", Callers = CallerKinds.User | CallerKinds.Service)]
public sealed record PlaceOrder(Guid CartId, string City) : ICommand<OrderReceipt>;

public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) => new(new OrderReceipt(command.CartId));
}

public sealed class PlaceOrderValidator : IValidator<PlaceOrder>
{
    public ValueTask<ValidationResult> ValidateAsync(PlaceOrder message, CancellationToken ct) => new(ValidationResult.Valid);
}

[Access(Callers = CallerKinds.All)]
public sealed record GetOrderStatus(Guid OrderId) : IQuery<string>;

public sealed class GetOrderStatusHandler : IQueryHandler<GetOrderStatus, string>
{
    public ValueTask<string> HandleAsync(GetOrderStatus query, CancellationToken ct) => new("packed");
}

public sealed class OwnOrdersOnly : IResourceAuthorizer<GetOrderStatus>
{
    public ValueTask<AuthorizationOutcome> AuthorizeAsync(GetOrderStatus message, ICallerContext caller, CancellationToken ct) => new(AuthorizationOutcome.Allow);
}

public sealed class RecordView : IAfterHandler<GetOrderStatus, string>
{
    public ValueTask AfterAsync(GetOrderStatus message, string result, CancellationToken ct) => default;
}

[Use(typeof(Timing<,>))]
public sealed record ShipOrder(Guid OrderId) : ICommand<string>;

public sealed class ShipOrderHandler : ICommandHandler<ShipOrder, string>
{
    public ValueTask<string> HandleAsync(ShipOrder command, CancellationToken ct) => new("shipped");
}

public sealed class ShipOrderGuard : IBeforeHandler<ShipOrder>
{
    public ValueTask<HookResult> BeforeAsync(ShipOrder message, CancellationToken ct) => new(HookResult.Continue);
}

public sealed class ShipOrderCleanup : IFinallyHandler<ShipOrder>
{
    public ValueTask FinallyAsync(ShipOrder message, Exception? exception, CancellationToken ct) => default;
}

public sealed class Timing<TMessage, TResult> : IBehavior<TMessage, TResult>
    where TMessage : IMessage
{
    public ValueTask<TResult> HandleAsync(TMessage message, Next<TMessage, TResult> next, CancellationToken ct) => next.InvokeAsync(message, ct);
}

[Access(Callers = CallerKinds.User)]
public sealed record WatchStock(string Sku) : IStreamQuery<int>;

public sealed class WatchStockHandler : IStreamQueryHandler<WatchStock, int>
{
    public async IAsyncEnumerable<int> HandleAsync(WatchStock query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        yield return 1;
    }
}

public sealed record OrderPlaced(Guid OrderId) : IEvent;

public sealed class ReserveStock : IEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct) => default;
}

public sealed class SendConfirmation : IEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct) => default;
}
