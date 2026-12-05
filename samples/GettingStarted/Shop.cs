using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Sinew;

namespace GettingStarted;

public sealed record ProductDto(string Sku, string Name, decimal Price);

public sealed record OrderReceipt(Guid OrderId, decimal Total);

/// <summary>Any caller may read the catalogue. Orders come from users; the sample also allows the system caller it runs as.</summary>
[Access(Callers = CallerKinds.All)]
public sealed record GetProduct(string Sku) : IQuery<ProductDto?>;

[Access(Policy = "Orders.Place", Callers = CallerKinds.User | CallerKinds.System)]
public sealed record PlaceOrder(string Sku, int Quantity) : ICommand<OrderReceipt>;

public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity) : IEvent;

public sealed class Catalogue
{
    private readonly Dictionary<string, ProductDto> _products = new(StringComparer.Ordinal)
    {
        ["SKU-1"] = new("SKU-1", "Espresso machine", 249.00m),
    };

    public ProductDto? Find(string sku) => _products.TryGetValue(sku, out var product) ? product : null;
}

public sealed class GetProductHandler(Catalogue catalogue) : IQueryHandler<GetProduct, ProductDto?>
{
    public ValueTask<ProductDto?> HandleAsync(GetProduct query, CancellationToken ct) => new(catalogue.Find(query.Sku));
}

public sealed class PlaceOrderValidator : IValidator<PlaceOrder>
{
    public ValueTask<ValidationResult> ValidateAsync(PlaceOrder message, CancellationToken ct) =>
        new(message.Quantity > 0
            ? ValidationResult.Valid
            : ValidationResult.Invalid(nameof(PlaceOrder.Quantity), "Quantity must be at least 1."));
}

public sealed class PlaceOrderHandler(Catalogue catalogue, IDispatcher dispatcher) : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
    {
        var product = catalogue.Find(command.Sku)
            ?? throw new DispatchFailedException(new DispatchProblem(FailureKind.NotFound, "unknown-sku", $"No product with SKU {command.Sku}.", null));

        var orderId = Guid.NewGuid();
        await dispatcher.PublishAsync(new OrderPlaced(orderId, command.Sku, command.Quantity), ct);
        return new OrderReceipt(orderId, product.Price * command.Quantity);
    }
}

public sealed class ReserveStockOnOrderPlaced : IEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        Console.WriteLine($"Reserved {evt.Quantity} x {evt.Sku} for order {evt.OrderId}.");
        return default;
    }
}

/// <summary>Allows the policies this sample knows. A real service would call its authorization system here.</summary>
public sealed class SamplePolicies : IAccessPolicyEvaluator
{
    public ValueTask<AccessDecision> EvaluateAsync(string policy, ICallerContext caller, CancellationToken ct) =>
        new(policy == "Orders.Place" ? AccessDecision.Allow : AccessDecision.Deny("policy-not-granted"));
}
