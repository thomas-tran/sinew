using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sinew;

namespace DocSamples.Validation;

public sealed record Address(string Line1, string City, string PostalCode, string Country);

public sealed record OrderReceipt(Guid OrderId);

// #region quick-start
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;

public sealed class PlaceOrderAddressValidator : IValidator<PlaceOrder>
{
    public ValueTask<ValidationResult> ValidateAsync(PlaceOrder cmd, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();

        if (string.IsNullOrWhiteSpace(cmd.ShipTo.Line1))
        {
            errors["ShipTo.Line1"] = ["Street address is required."];
        }

        if (cmd.ShipTo.PostalCode.Length != 4 || !cmd.ShipTo.PostalCode.All(char.IsAsciiDigit))
        {
            errors["ShipTo.PostalCode"] = ["Postal code must be four digits."];
        }

        return new(errors.Count == 0 ? ValidationResult.Valid : ValidationResult.Invalid(errors));
    }
}

public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public ValueTask<OrderReceipt> HandleAsync(PlaceOrder cmd, CancellationToken ct) =>
        new(new OrderReceipt(Guid.CreateVersion7()));
}
// #endregion quick-start

// #region result-members
public static class ValidationResultExamples
{
    public static ValidationResult Valid() => ValidationResult.Valid;

    public static ValidationResult OneError() =>
        ValidationResult.Invalid("ShipTo.Country", "We do not ship to this country.");

    public static ValidationResult SeveralErrors() =>
        ValidationResult.Invalid(new Dictionary<string, string[]>
        {
            ["ShipTo.Line1"] = ["Street address is required."],
            ["ShipTo.PostalCode"] = ["Postal code must be four digits.", "Postal code must match the city."],
        });
}
// #endregion result-members

// #region shipping-countries
public interface IShippingCountries
{
    bool Ships(string country);
}

public sealed class ConfiguredShippingCountries(params string[] countries) : IShippingCountries
{
    public bool Ships(string country) => countries.Contains(country, StringComparer.OrdinalIgnoreCase);
}

// A second validator for the same message. Validators run in full type name order and stop at the first one that fails,
// so this one runs only when PlaceOrderAddressValidator found nothing wrong
public sealed class PlaceOrderShippingValidator(IShippingCountries countries) : IValidator<PlaceOrder>
{
    public ValueTask<ValidationResult> ValidateAsync(PlaceOrder cmd, CancellationToken ct) =>
        new(countries.Ships(cmd.ShipTo.Country)
            ? ValidationResult.Valid
            : ValidationResult.Invalid("ShipTo.Country", $"We do not ship to {cmd.ShipTo.Country}."));
}
// #endregion shipping-countries

// #region shared-validator
public interface IFlashSaleLine : IMessage
{
    string Sku { get; }

    int Quantity { get; }
}

public interface IFlashSaleRules
{
    int MaxPerOrder(string sku);
}

public sealed class FlashSaleRules : IFlashSaleRules
{
    public int MaxPerOrder(string sku) => sku == "LAMP-01" ? 2 : 20;
}

// One validator for every message that implements IFlashSaleLine
public sealed class QuantityWithinFlashSaleLimit(IFlashSaleRules rules) : IValidator<IFlashSaleLine>
{
    public ValueTask<ValidationResult> ValidateAsync(IFlashSaleLine message, CancellationToken ct)
    {
        var max = rules.MaxPerOrder(message.Sku);
        return new(message.Quantity <= max
            ? ValidationResult.Valid
            : ValidationResult.Invalid(nameof(IFlashSaleLine.Quantity), $"At most {max} per order during the sale."));
    }
}

public sealed record AddToCart(Guid CartId, string Sku, int Quantity) : ICommand, IFlashSaleLine;

public sealed record ReserveForFlashSale(string Sku, int Quantity) : ICommand, IFlashSaleLine;

public sealed class AddToCartHandler(CartState carts) : ICommandHandler<AddToCart>
{
    public ValueTask HandleAsync(AddToCart command, CancellationToken ct)
    {
        carts.Lines.Add((command.CartId, command.Sku, command.Quantity));
        return default;
    }
}

public sealed class ReserveForFlashSaleHandler : ICommandHandler<ReserveForFlashSale>
{
    public ValueTask HandleAsync(ReserveForFlashSale command, CancellationToken ct) => default;
}
// #endregion shared-validator

// #region before-hook
/// <summary>Which carts have been checked out. Thread-safe state would be needed outside a sample.</summary>
public sealed class CartState
{
    public HashSet<Guid> Closed { get; } = [];

    public List<(Guid CartId, string Sku, int Quantity)> Lines { get; } = [];
}

// Needs current state, so it is a before hook and not a validator
public sealed class CartMustBeOpen(CartState carts) : IBeforeHandler<AddToCart>
{
    public ValueTask<HookResult> BeforeAsync(AddToCart cmd, CancellationToken ct) =>
        new(carts.Closed.Contains(cmd.CartId)
            ? HookResult.Invalid("The cart has already been checked out.")
            : HookResult.Continue);
}
// #endregion before-hook

// #region resource-authorizer
public sealed record GetOrderStatus(Guid OrderId) : IQuery<string>;

public sealed class GetOrderStatusHandler : IQueryHandler<GetOrderStatus, string>
{
    public ValueTask<string> HandleAsync(GetOrderStatus query, CancellationToken ct) => new("packed");
}

public sealed class OrderOwners
{
    public Dictionary<Guid, string> ByOrder { get; } = [];
}

public sealed class OwnOrdersOnly(OrderOwners owners) : IResourceAuthorizer<GetOrderStatus>
{
    public ValueTask<AuthorizationOutcome> AuthorizeAsync(GetOrderStatus message, ICallerContext caller, CancellationToken ct) =>
        new(owners.ByOrder.TryGetValue(message.OrderId, out var owner) && owner == caller.UserId
            ? AuthorizationOutcome.Allow
            : AuthorizationOutcome.NotFound);   // not Deny: a stranger must not learn that the order exists
}
// #endregion resource-authorizer

public static class Checkout
{
    // #region try-send
    public static async ValueTask<string> PlaceAsync(IDispatcher dispatcher, Guid cartId, Address shipTo, CancellationToken ct)
    {
        var result = await dispatcher.TrySendAsync(new PlaceOrder(cartId, shipTo), ct);

        if (result.Failure == FailureKind.Invalid)
        {
            // Problem.Errors is keyed by the member names the validator used
            return string.Join("; ", result.Problem!.Errors!.Select(e => $"{e.Key}: {string.Join(' ', e.Value)}"));
        }

        return result.IsSuccess ? $"Placed {result.Value!.OrderId}" : $"Failed: {result.Failure}";
    }
    // #endregion try-send
}
