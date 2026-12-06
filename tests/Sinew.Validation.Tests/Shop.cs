using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Validation;

namespace Sinew.Validation.Tests;

// [ValidatableType] is the Microsoft.Extensions.Validation marker. On .NET 10 it is experimental (ASP0029); this project builds
// with TreatWarningsAsErrors, so a leak of that diagnostic through Sinew.Validation would fail the build of this file.

public sealed record OrderLine([property: Range(1, 100)] int Quantity);

[ValidatableType]
public sealed record PlaceOrder(
    [property: Required, StringLength(5)] string City,
    [property: Range(1, 10)] int Quantity,
    List<OrderLine> Lines) : ICommand<string>;

public sealed class PlaceOrderHandler(HandlerLog log) : ICommandHandler<PlaceOrder, string>
{
    public ValueTask<string> HandleAsync(PlaceOrder command, CancellationToken ct)
    {
        log.Calls++;
        return new("placed");
    }
}

public sealed class PlaceOrderValidator(AttributeValidationEngine engine) : AttributeValidator<PlaceOrder>(engine);

[ValidatableType]
public sealed record Refund(string Reason, decimal Amount) : ICommand<string>, IValidatableObject
{
    public IEnumerable<System.ComponentModel.DataAnnotations.ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Amount <= 0)
        {
            yield return new("Amount must be positive.", [nameof(Amount)]);
        }
    }
}

public sealed class RefundHandler(HandlerLog log) : ICommandHandler<Refund, string>
{
    public ValueTask<string> HandleAsync(Refund command, CancellationToken ct)
    {
        log.Calls++;
        return new("refunded");
    }
}

public sealed class RefundValidator(AttributeValidationEngine engine) : AttributeValidator<Refund>(engine);

/// <summary>Has a validator but forgot the marker, so Microsoft.Extensions.Validation knows nothing about it.</summary>
public sealed record Unmarked([property: Required] string Name) : ICommand<string>;

public sealed class UnmarkedHandler(HandlerLog log) : ICommandHandler<Unmarked, string>
{
    public ValueTask<string> HandleAsync(Unmarked command, CancellationToken ct)
    {
        log.Calls++;
        return new("ok");
    }
}

public sealed class UnmarkedValidator(AttributeValidationEngine engine) : AttributeValidator<Unmarked>(engine);

public sealed class HandlerLog
{
    public int Calls { get; set; }
}
