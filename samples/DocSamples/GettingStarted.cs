using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew;

namespace DocSamples.GettingStarted;

// #region data
public sealed record Product(string Sku, string Name, decimal Price);

/// <summary>An in-memory catalogue. A real service would read a database; the handlers would not change.</summary>
public sealed class Catalogue
{
    private readonly Dictionary<string, Product> _products = new(StringComparer.Ordinal)
    {
        ["LAMP-01"] = new("LAMP-01", "Desk lamp", 29.99m),
        ["KETTLE-02"] = new("KETTLE-02", "Kettle", 49.00m),
    };

    public Product? Find(string sku) => _products.GetValueOrDefault(sku);
}

/// <summary>Stock on hand per SKU. Thread-safe, because event handlers of different requests share it.</summary>
public sealed class Inventory
{
    private readonly Dictionary<string, int> _available = new(StringComparer.Ordinal)
    {
        ["LAMP-01"] = 10,
        ["KETTLE-02"] = 4,
    };

    private readonly object _gate = new();

    public int Available(string sku)
    {
        lock (_gate)
        {
            return _available.GetValueOrDefault(sku);
        }
    }

    public void Reserve(string sku, int quantity)
    {
        lock (_gate)
        {
            _available[sku] = _available.GetValueOrDefault(sku) - quantity;
        }
    }
}
// #endregion data

// #region query
[Access(Callers = CallerKinds.All)]
public sealed record GetProduct(string Sku) : IQuery<Product?>;

public sealed class GetProductHandler(Catalogue catalogue) : IQueryHandler<GetProduct, Product?>
{
    public ValueTask<Product?> HandleAsync(GetProduct query, CancellationToken ct) => new(catalogue.Find(query.Sku));
}
// #endregion query

// #region command
[Access(Policy = "Orders.Place", Callers = CallerKinds.User | CallerKinds.System)]
public sealed record PlaceOrder(string Sku, int Quantity) : ICommand<OrderReceipt>;

public sealed record OrderReceipt(Guid OrderId, decimal Total);

public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity) : IEvent;

public sealed class PlaceOrderHandler(Catalogue catalogue, IDispatcher dispatcher) : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
    {
        var product = catalogue.Find(command.Sku)
            ?? throw new DispatchFailedException(
                new DispatchProblem(FailureKind.NotFound, "unknown-sku", $"No product with SKU {command.Sku}."));

        var orderId = Guid.CreateVersion7();
        await dispatcher.PublishAsync(new OrderPlaced(orderId, command.Sku, command.Quantity), ct);

        return new OrderReceipt(orderId, product.Price * command.Quantity);
    }
}
// #endregion command

// #region validator
public sealed class PlaceOrderValidator : IValidator<PlaceOrder>
{
    public ValueTask<ValidationResult> ValidateAsync(PlaceOrder message, CancellationToken ct) =>
        new(message.Quantity > 0
            ? ValidationResult.Valid
            : ValidationResult.Invalid(nameof(PlaceOrder.Quantity), "Quantity must be at least 1."));
}
// #endregion validator

// #region event-handler
public sealed class ReserveStockOnOrderPlaced(Inventory inventory) : IEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        inventory.Reserve(evt.Sku, evt.Quantity);
        return default;
    }
}
// #endregion event-handler

// #region policy
/// <summary>Allows the one policy this sample uses. A real service would call its authorization system here.</summary>
public sealed class ShopPolicies : IAccessPolicyEvaluator
{
    public ValueTask<AccessDecision> EvaluateAsync(string policy, ICallerContext caller, CancellationToken ct) =>
        new(policy == "Orders.Place" ? AccessDecision.Allow : AccessDecision.Deny("policy-not-granted"));
}
// #endregion policy

public static class Walkthrough
{
    // #region wiring
    public static ServiceProvider BuildProvider() =>
        new ServiceCollection()
            .AddSingleton<Catalogue>()
            .AddSingleton<Inventory>()
            .AddSingleton<IAccessPolicyEvaluator, ShopPolicies>()
            .AddSinew()
            .AddDocSamplesModule()   // generated from the handlers in this project
            .BuildServiceProvider(validateScopes: true);
    // #endregion wiring

    // #region run
    public static async Task RunAsync(TextWriter output)
    {
        await using var provider = BuildProvider();

        // An entry adapter would create a scope per request and set the verified caller once.
        // This program is its own entry, so it runs as the system caller and says why.
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("walkthrough"));
        var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();

        var product = await dispatcher.SendAsync(new GetProduct("LAMP-01"));
        await output.WriteLineAsync($"Product: {product?.Name} at {product?.Price:F2}");

        var receipt = await dispatcher.SendAsync(new PlaceOrder("LAMP-01", 2));
        await output.WriteLineAsync($"Order {receipt.OrderId} total {receipt.Total:F2}");

        var invalid = await dispatcher.TrySendAsync(new PlaceOrder("LAMP-01", 0));
        await output.WriteLineAsync($"Quantity 0: {invalid.Failure} - {invalid.Problem?.Errors?[nameof(PlaceOrder.Quantity)][0]}");
    }
    // #endregion run
}
