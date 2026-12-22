using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.AspNetCore.Tests;

public sealed record OrderReceipt(Guid OrderId);

public sealed record ProductDto(string Sku, string Name);

public sealed record CallerDto(string Kind, string? UserId, string? ServiceId, DateTimeOffset? Deadline);

[Access(Policy = "Orders.Place", Callers = CallerKinds.User | CallerKinds.Service)]
public sealed record PlaceOrder(Guid CartId, string City) : ICommand<OrderReceipt>;

public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) => new(new OrderReceipt(command.CartId));
}

public sealed class PlaceOrderValidator : IValidator<PlaceOrder>
{
    public ValueTask<ValidationResult> ValidateAsync(PlaceOrder message, CancellationToken ct) =>
        new(string.IsNullOrWhiteSpace(message.City)
            ? ValidationResult.Invalid(nameof(PlaceOrder.City), "City is required.")
            : ValidationResult.Valid);
}

[Access(Callers = CallerKinds.User)]
public sealed record CancelOrder(Guid OrderId) : ICommand;

public sealed class CancelOrderHandler : ICommandHandler<CancelOrder>
{
    public ValueTask HandleAsync(CancelOrder command, CancellationToken ct) => default;
}

[Access(Callers = CallerKinds.User)]
public sealed record ChangeShippingAddress(Guid OrderId, string City) : ICommand<string>;

public sealed class ChangeShippingAddressHandler : ICommandHandler<ChangeShippingAddress, string>
{
    public ValueTask<string> HandleAsync(ChangeShippingAddress command, CancellationToken ct) => new($"{command.OrderId}:{command.City}");
}

[Access(Callers = CallerKinds.User | CallerKinds.Service)]
public sealed record GetOrderStatus(Guid OrderId) : IQuery<string>;

public sealed class GetOrderStatusHandler : IQueryHandler<GetOrderStatus, string>
{
    public ValueTask<string> HandleAsync(GetOrderStatus query, CancellationToken ct) => new("packed");
}

/// <summary>Uses <c>required</c> members, which System.Text.Json refuses to deserialize when they are missing.</summary>
[Access(Callers = CallerKinds.User)]
public sealed record AddToCart : ICommand
{
    public required Guid CartId { get; init; }

    public required string Sku { get; init; }

    public int Quantity { get; init; } = 1;
}

public sealed class AddToCartHandler : ICommandHandler<AddToCart>
{
    public ValueTask HandleAsync(AddToCart command, CancellationToken ct) => default;
}

/// <summary>Other people's orders do not exist for the caller, so a stranger learns nothing about them.</summary>
public sealed class OwnOrdersOnly : IResourceAuthorizer<GetOrderStatus>
{
    public static readonly Guid OwnedOrder = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    public static readonly Guid ForbiddenOrder = Guid.Parse("00000000-0000-0000-0000-0000000000f0");

    public ValueTask<AuthorizationOutcome> AuthorizeAsync(GetOrderStatus message, ICallerContext caller, CancellationToken ct) =>
        new(message.OrderId == OwnedOrder ? AuthorizationOutcome.Allow
            : message.OrderId == ForbiddenOrder ? AuthorizationOutcome.Deny
            : AuthorizationOutcome.NotFound);
}

[Access(Callers = CallerKinds.User | CallerKinds.Service)]
public sealed record GetProduct(string Sku) : IQuery<ProductDto?>;

public sealed class GetProductHandler : IQueryHandler<GetProduct, ProductDto?>
{
    public ValueTask<ProductDto?> HandleAsync(GetProduct query, CancellationToken ct) =>
        new(query.Sku == "SKU-1" ? new ProductDto("SKU-1", "Kettle") : null);
}

[Access(Callers = CallerKinds.User | CallerKinds.Service)]
public sealed record SearchOrders(string? Status, int Page, bool OpenOnly, string[]? Tags) : IQuery<string>;

public sealed class SearchOrdersHandler : IQueryHandler<SearchOrders, string>
{
    public ValueTask<string> HandleAsync(SearchOrders query, CancellationToken ct) =>
        new($"status={query.Status};page={query.Page};open={query.OpenOnly};tags={string.Join('|', query.Tags ?? [])}");
}

public enum OrderState
{
    Open = 0,
    Packed = 1,
}

[Access(Callers = CallerKinds.User | CallerKinds.Service)]
public sealed record FilterOrders(OrderState State, bool Express, OrderState[]? Also) : IQuery<string>;

public sealed class FilterOrdersHandler : IQueryHandler<FilterOrders, string>
{
    public ValueTask<string> HandleAsync(FilterOrders query, CancellationToken ct) =>
        new($"state={query.State};express={query.Express};also={string.Join('|', query.Also ?? [])}");
}

/// <summary>Echoes the caller the handler sees, so tests can check what the HTTP adapter established.</summary>
[Access(Callers = CallerKinds.User | CallerKinds.Service)]
public sealed record WhoAmI : IQuery<CallerDto>;

public sealed class WhoAmIHandler(ICallerContext caller) : IQueryHandler<WhoAmI, CallerDto>
{
    public ValueTask<CallerDto> HandleAsync(WhoAmI query, CancellationToken ct) =>
        new(new CallerDto(caller.Kind.ToString(), caller.UserId, caller.ServiceId, caller.Deadline));
}

/// <summary>Fails the way the Mode says, to check how each failure kind reaches the client.</summary>
[Access(Callers = CallerKinds.User)]
public sealed record Probe(string Mode) : ICommand<string>;

public sealed class ProbeHandler : ICommandHandler<Probe, string>
{
    public ValueTask<string> HandleAsync(Probe command, CancellationToken ct) => command.Mode switch
    {
        "conflict" => throw new DispatchFailedException(new DispatchProblem(FailureKind.Conflict, "cart-checked-out", "Cart already checked out")),
        "shed" => throw new DispatchFailedException(new DispatchProblem(FailureKind.Shed, "overloaded", "Too busy")),
        "notfound" => throw new DispatchFailedException(new DispatchProblem(FailureKind.NotFound, "no-such-cart", "Cart 7 does not exist")),
        "invalid" => throw new DispatchFailedException(new DispatchProblem(FailureKind.Invalid, "bad-quantity", "Quantity must be positive")),
        "boom" => throw new InvalidOperationException("connection string Server=db;Password=hunter2"),
        _ => new("ok"),
    };
}

/// <summary>Signals that it started and then waits for cancellation, to test a client that goes away.</summary>
[Access(Callers = CallerKinds.User)]
public sealed record SlowQuery : IQuery<string>;

public sealed class SlowQueryHandler(Handshake handshake) : IQueryHandler<SlowQuery, string>
{
    public async ValueTask<string> HandleAsync(SlowQuery query, CancellationToken ct)
    {
        handshake.Started.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
        return "never";
    }
}

public sealed class Handshake
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>No <c>[Access]</c>: internal, so it must not be bindable to HTTP.</summary>
public sealed record RecalculateCartTotals(Guid CartId) : ICommand;

public sealed class RecalculateCartTotalsHandler : ICommandHandler<RecalculateCartTotals>
{
    public ValueTask HandleAsync(RecalculateCartTotals command, CancellationToken ct) => default;
}

/// <summary>Only consumers can call it, and HTTP callers are never workloads.</summary>
[Access(Callers = CallerKinds.Workload)]
public sealed record SyncInventory(string Sku) : ICommand;

public sealed class SyncInventoryHandler : ICommandHandler<SyncInventory>
{
    public ValueTask HandleAsync(SyncInventory command, CancellationToken ct) => default;
}

public sealed record Reservation(int Number, string Sku);

/// <summary>Counts handler runs, so a test can tell a replay from a second execution.</summary>
public sealed class RunCounter
{
    private int _runs;

    public int Runs => Volatile.Read(ref _runs);

    /// <summary>When set, <see cref="ReserveStockHandler"/> waits for it, to hold a request in flight.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Next() => Interlocked.Increment(ref _runs);
}

[Access(Callers = CallerKinds.User)]
public sealed record ReserveStock(string Sku, int Quantity) : ICommand<Reservation>;

public sealed class ReserveStockHandler(RunCounter counter) : ICommandHandler<ReserveStock, Reservation>
{
    public async ValueTask<Reservation> HandleAsync(ReserveStock command, CancellationToken ct)
    {
        var number = counter.Next();
        counter.Entered.TrySetResult();
        if (counter.Gate is { } gate)
        {
            await gate.Task.WaitAsync(ct);
        }

        // A failure the client may retry: the handler's work is not kept.
        return command.Sku == "boom" ? throw new InvalidOperationException("storage is down") : new Reservation(number, command.Sku);
    }
}

public sealed record PriceRange(decimal From, decimal To);

/// <summary>Has every kind of property a query string can and cannot fill: required, nullable, with a default, computed and complex.</summary>
[Access(Callers = CallerKinds.User)]
public sealed record BrowseCatalog(int? MaxPrice, OrderState State, int PageSize = 20) : IQuery<string>
{
    public required string Category { get; init; }

    public PriceRange? Range { get; init; }

    public bool IsLargePage => PageSize > 100;
}

public sealed class BrowseCatalogHandler : IQueryHandler<BrowseCatalog, string>
{
    public ValueTask<string> HandleAsync(BrowseCatalog query, CancellationToken ct) => new($"{query.Category}:{query.PageSize}");
}
