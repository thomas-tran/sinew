# Validation

Validation checks that a message is well-formed before any handler, behavior or transaction runs. Sinew runs it as a fixed pipeline stage on every route, local or messaging. You declare rules with DataAnnotations attributes on the message, write an `IValidator<TMessage>` for rules that need code, or both. Failures become a 400 ProblemDetails on HTTP, a `FailureKind.Invalid` result from `TrySendAsync`, and quarantine on message routes.

## Quick start

```csharp
[Access(Policy = "Orders.Place")]
[Transactional, Idempotent]
public sealed record PlaceOrder(
    Guid CartId,
    [Required] Address ShipTo) : ICommand<OrderReceipt>;

public sealed record Address(
    [Required, StringLength(100)] string Line1,
    string? Line2,
    [Required, StringLength(50)] string City,
    [Required, RegularExpression("^[0-9]{4}$")] string PostalCode,
    [Required, StringLength(2, MinimumLength = 2)] string Country);
```

```csharp
app.MapCommand<PlaceOrder>("/orders");
```

A request with a missing postal code never reaches `PlaceOrderHandler`:

```json
HTTP/1.1 400 Bad Request
Content-Type: application/problem+json

{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1",
  "title": "One or more validation errors occurred.",
  "status": 400,
  "errors": {
    "shipTo.postalCode": [ "The PostalCode field is required." ]
  },
  "traceId": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
}
```

::: warning What is built
Attribute validation is an opt-in package in stage 2, not automatic. Add `Sinew.Validation`, mark the message with `[ValidatableType]` (namespace `Microsoft.Extensions.Validation`), call `services.AddValidation()` and `services.AddSinewAttributeValidation()`, and declare one validator per message: `public sealed class PlaceOrderValidator(AttributeValidationEngine engine) : AttributeValidator<PlaceOrder>(engine);`. Sinew finds that class like any hand-written `IValidator<TMessage>`. Without the package, hand-written `IValidator<TMessage>` classes work as before and attributes are not read. The "no registration" behaviour described below is the target, not the current state.
:::

## How it works

Validation is stage 5 of the pipeline, after admission, access and rate limiting, and before resource authorization, behaviors and the unit of work:

```text
Telemetry → Admission → Access → Rate limit → Validation → Resource authorization → Behaviors → Unit of work → Handler
```

Placing it after access means an anonymous caller cannot probe your validation rules. Placing it before the unit of work means an invalid request never opens a transaction or reserves an idempotency key.

The stage runs, in order:

1. **Attribute rules**, through the `Microsoft.Extensions.Validation` adapter. This includes nested records and collection items (`lines[2].quantity`) and `IValidatableObject`.
2. **Every `IValidator<TMessage>`** for the message type, including generic validators whose constraints match.

All errors from both steps are merged into one result. If there are any, the pipeline stops.

## Attribute rules

Any `System.ComponentModel.DataAnnotations` attribute works on record parameters, properties and nested types:

```csharp
public sealed record AddToCart(
    Guid CartId,
    [Required, StringLength(32)] string Sku,
    [Range(1, 20)] int Quantity) : ICommand;
```

Rules that span several properties of one message can implement `IValidatableObject`:

```csharp
public sealed record ApplyDiscount(Guid CartId, decimal? Percent, decimal? Amount) : ICommand, IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (Percent is null == Amount is null)
            yield return new ValidationResult("Set either Percent or Amount, not both.", [nameof(Percent), nameof(Amount)]);
    }
}
```

Note that `ValidationResult` here is the DataAnnotations type. Sinew's own result type has the same name in the `Sinew` namespace; alias one of them if a file uses both.

Order of attribute validation follows `Microsoft.Extensions.Validation`: property attributes first, then type-level attributes, then `IValidatableObject`. A property error skips the later steps for that object. Use `[SkipValidation]` on a property or type to exclude it.

## IValidator&lt;TMessage&gt;

Write a validator when a rule needs code, configuration or a service:

```csharp
public sealed class PlaceOrderValidator(IShippingCountries countries) : IValidator<PlaceOrder>
{
    public ValueTask<ValidationResult> ValidateAsync(PlaceOrder cmd, CancellationToken ct)
    {
        if (!countries.Ships(cmd.ShipTo.Country))
            return ValueTask.FromResult(ValidationResult.Invalid("ShipTo.Country", $"We do not ship to {cmd.ShipTo.Country}."));

        return ValueTask.FromResult(ValidationResult.Valid);
    }
}
```

| Member | Meaning |
|---|---|
| `ValidationResult.Valid` | No errors |
| `ValidationResult.Invalid(string member, string message)` | One error |
| `ValidationResult.Invalid(IDictionary<string, string[]> errors)` | Several errors, keyed by member path |

Validators are discovered by the generator and registered as scoped (singleton when they have no constructor parameters). A message can have several validators; all run, and errors are merged.

### Generic validators

A generic validator applies to every message that satisfies its constraints, like a generic behavior:

```csharp
public interface IHasQuantity { int Quantity { get; } }

public sealed class QuantityWithinFlashSaleLimit<TMessage>(IFlashSaleRules rules) : IValidator<TMessage>
    where TMessage : IHasQuantity, IHasSku
{
    public ValueTask<ValidationResult> ValidateAsync(TMessage message, CancellationToken ct) =>
        ValueTask.FromResult(message.Quantity <= rules.MaxPerOrder(message.Sku)
            ? ValidationResult.Valid
            : ValidationResult.Invalid(nameof(IHasQuantity.Quantity), $"At most {rules.MaxPerOrder(message.Sku)} per order during the sale."));
}
```

### Validators versus before hooks

Validation runs outside the transaction. Use it for rules about the message itself: shape, ranges, formats, allowed values. Rules about the current state of data belong in a before hook, which runs inside the transaction and reads the same snapshot the handler writes to:

| Rule | Where |
|---|---|
| Quantity between 1 and 20 | Attribute |
| Country is one we ship to (from configuration) | `IValidator<T>` |
| SKU exists in the catalog (read-only reference data) | `IValidator<T>` is acceptable |
| Cart is still open | Before hook returning `HookResult.Invalid` |
| Order is not yet shipped | Before hook returning `HookResult.Invalid` |
| Caller owns the order | `IResourceAuthorizer<T>` |

A validator that calls the database on every request adds latency to the hot path and can still race with concurrent writes. Keep validators fast and side-effect free. See [middleware](/guide/handlers/middleware#before-hooks-and-hookresult).

### Using FluentValidation

Sinew does not depend on FluentValidation, but adapting it takes a few lines:

```csharp
public sealed class FluentValidationAdapter<TMessage>(IEnumerable<FluentValidation.IValidator<TMessage>> validators)
    : Sinew.IValidator<TMessage>
{
    public async ValueTask<Sinew.ValidationResult> ValidateAsync(TMessage message, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        foreach (var v in validators)
        {
            var result = await v.ValidateAsync(message, ct);
            foreach (var group in result.Errors.GroupBy(e => e.PropertyName))
                errors[group.Key] = group.Select(e => e.ErrorMessage).ToArray();
        }
        return errors.Count == 0 ? Sinew.ValidationResult.Valid : Sinew.ValidationResult.Invalid(errors);
    }
}
```

Register FluentValidation's validators in DI as usual. The open-generic adapter is closed over every message at build time, so FluentValidation's reflection-based rule building is the only part that is not AOT-friendly.

## .NET 10 and .NET 11

`Sinew.Validation` is backed by `Microsoft.Extensions.Validation` (MIT, Microsoft), which it references at 10.0.x for `net10.0` and 11.0.0 for `net11.0`. Your messages and validators look the same on both targets.

| | .NET 10 | .NET 11 |
|---|---|---|
| `Microsoft.Extensions.Validation` API | Experimental resolver API (diagnostic ASP0029) | Reshaped API (`IValidatableTypeInfo`, `ValidationError`) |
| Warnings in your build | None from Sinew: the package's `buildTransitive` props suppress ASP0029 in consumer projects | None |
| Nested records, collections, `IValidatableObject` | Yes | Yes |

The package suppresses the single diagnostic ASP0029 in every project that references it, because a message marked `[ValidatableType]` does not compile warning-free on .NET 10 otherwise. That also hides ASP0029 for any other experimental call in those projects. Messages that are not marked fail closed: the validator throws `InvalidOperationException` naming the type, instead of letting the message through unvalidated.

You must call `AddValidation()` yourself in the project that declares the messages. Its source generator intercepts that call, so Sinew cannot make it for you. Validation-related behaviour of the package is not yet measured under Native AOT; the generated metadata is source-generated, and the sample in this repository does not use it.

## ProblemDetails mapping

| Entry | Validation failure becomes |
|---|---|
| `MapCommand`, `MapQuery`, `MapStream` | 400 with `HttpValidationProblemDetails`: `errors` keyed by member path |
| `dispatcher.TrySendAsync` | `DispatchResult<T>` with `Failure = FailureKind.Invalid` and `Problem` set |
| `dispatcher.SendAsync` | `DispatchException` with `Failure = FailureKind.Invalid` and `Problem` set |
| MCP tool | A tool error containing the same ProblemDetails, so the agent can correct its arguments |
| Consumer host or local queue | Quarantine with reason `Invalid` |

Member paths use the wire names of properties (`shipTo.postalCode` when the JSON codec uses camelCase), so a client can match errors to the fields it sent. Paths returned by validators in C# form (`ShipTo.Country`) are converted the same way. Customize the response body by registering an `IProblemDetailsService`, as for any ASP.NET Core app.

`TrySendAsync` avoids exceptions on the expected failure path. Endpoint bindings use it, and so should your own code when invalid input is common:

```csharp
var result = await dispatcher.TrySendAsync(new PlaceOrder(cartId, shipTo), ct);
if (result.Failure == FailureKind.Invalid)
    return TypedResults.ValidationProblem(result.Problem!.Errors);
```

## Validation on message routes

Validation runs for messages received from a transport too. A message is validated after deserialization and envelope checks, before the handler's transaction begins.

An invalid message is a permanent failure: retrying it cannot fix it. So it is:

1. **Not retried.** The error policy is skipped.
2. **Quarantined** with reason `Invalid` and the validation errors attached, so an operator can see what was wrong.
3. **Subject to the poison policy on ordered routes.** With `OnPoison.ParkKey` (the default), the key stays blocked and an alert fires; with `OnPoison.SkipAndContinue`, the key is released. See [error handling](/guide/handlers/error-handling#poison-policy-for-ordered-routes).

```text
quarantine  orders.order-placed  3f1c...  reason=Invalid
  lines[0].quantity: The field Quantity must be between 1 and 1000.
  handler=Shop.Inventory.ReserveStock  tenant=seller-42  attempts=1
```

Invalid messages usually mean the producer and consumer disagree about the contract. Fix the producer (or relax the rule), deploy, then replay from quarantine. See [quarantine](/guide/durability/quarantine).

::: warning
Do not add stricter validation to a consumer for messages that are already in flight. Every queued message that breaks the new rule will be quarantined. Tighten rules at the producer first.
:::

## Failure behaviour

| Situation | Result |
|---|---|
| Attribute or validator error | Pipeline stops; no behavior, transaction or handler runs |
| A validator throws | Treated as a handler exception, not as invalid input: 500 on HTTP, retried on message routes |
| A validator is cancelled | `OperationCanceledException` propagates; transient on message routes |

## Testing

```csharp
[Fact]
public async Task Missing_postal_code_is_rejected()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());

    var result = await host.TrySendAsync(
        new PlaceOrder(cartId, shipTo with { PostalCode = "" }),
        caller: TestCaller.User(customerId));

    result.Failure.Should().Be(FailureKind.Invalid);
    result.Problem!.Errors.Should().ContainKey("shipTo.postalCode");
}

[Fact]
public async Task Invalid_message_is_quarantined_not_retried()
{
    await using var host = await TestHost.StartAsync(s => s.AddInventoryModule());

    await host.DeliverAsync(new OrderPlaced(orderId, customerId, [new OrderLine("SKU-1", Quantity: 0)], 0m));

    host.Quarantined().Should().ContainSingle(q => q.Reason == "Invalid" && q.Attempts == 1);
}

[Fact]
public async Task Validator_unit_test()
{
    var validator = new PlaceOrderValidator(new FakeShippingCountries("AU", "NZ"));

    var result = await validator.ValidateAsync(new PlaceOrder(cartId, shipTo with { Country = "US" }), CancellationToken.None);

    result.IsValid.Should().BeFalse();
}
```

## Related

- [Middleware](/guide/handlers/middleware)
- [Error handling](/guide/handlers/error-handling)
- [HTTP bindings](/guide/http)
- [Quarantine](/guide/durability/quarantine)
- [Target frameworks](/introduction/target-frameworks)
