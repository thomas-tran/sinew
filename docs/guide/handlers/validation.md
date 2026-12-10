---
title: Validation
description: "How the validation stage checks a message with IValidator&lt;TMessage&gt; or opt-in DataAnnotations before any behavior or handler runs."
type: concept
area: dispatch
verified: 5457b84
---

# Validation

Validation checks that a message is well-formed before any behavior or handler runs. Sinew runs it as a fixed pipeline stage on every command, query and stream query. You write rules in code with `IValidator<TMessage>`. Failures become a `FailureKind.Invalid` result from `TrySendAsync` and a `DispatchFailedException` from `SendAsync`.

Every C# block on this page comes from `samples/DocSamples` (compiled in CI) or `tests/DocSamples.Tests` (run in CI). Features that are not built are listed under [Limits and non-goals](#limits-and-non-goals).

::: info Status
Built. Tested on .NET 10 and .NET 11: the validation stage, `IValidator<TMessage>`, opt-in attribute validation in `Sinew.Validation`, and the HTTP 400 mapping in `Sinew.AspNetCore`. Not built: a validation stage for events, so a message that the consumer host delivers to an `IEventHandler<T>` is not validated. Not verified: validation under Native AOT.
:::

## Quick start

<<< @/../samples/DocSamples/Validation.cs#quick-start{csharp}

A request with a bad postal code never reaches `PlaceOrderHandler`, and the caller gets the failure with the field errors:

<<< @/../tests/DocSamples.Tests/ValidationTests.cs#test-invalid{csharp}

The generator finds the validator; there is nothing to register apart from the module (`AddDocSamplesModule()`) and whatever services your validators take.

::: warning What is built
Attribute validation is an opt-in package, not automatic. Add `Sinew.Validation`, mark the message with `[ValidatableType]` (namespace `Microsoft.Extensions.Validation`), call `services.AddValidation()` and `services.AddSinewAttributeValidation()`, and declare one validator per message: `public sealed class PlaceOrderValidator(AttributeValidationEngine engine) : AttributeValidator<PlaceOrder>(engine);`. Sinew finds that class like any hand-written `IValidator<TMessage>`. Without the package, hand-written `IValidator<TMessage>` classes work as before and attributes are not read.
:::

## How it works

Validation runs after admission and access, and before resource authorization, behaviors, hooks and the handler:

```text
Telemetry → Admission → Access → Validation → Resource authorization → Behaviors → Before hooks → Handler → After hooks → Finally hooks
```

Placing it after access means a caller that may not use the route cannot probe your validation rules. The stage runs every `IValidator<TMessage>` that applies to the message type: validators written for the type itself and validators written for an interface or base type it implements. They run in the order of their full type name and **stop at the first validator that returns errors**. One validator reports all the errors it finds; validators after a failing one do not run.

<<< @/../samples/DocSamples/Validation.cs#shipping-countries{csharp}

<<< @/../tests/DocSamples.Tests/ValidationTests.cs#test-first-failing-validator{csharp}

Order cheap checks first by naming: the address validator runs before the shipping validator, which could consult a service.

## IValidator&lt;TMessage&gt;

Write a validator when a rule needs code, configuration or a service. Validators are discovered by the generator and registered as scoped, so they can take scoped services.

| Member | Meaning |
|---|---|
| `ValidationResult.Valid` | No errors |
| `ValidationResult.Invalid(string field, string error)` | One error. An empty field name means the message as a whole |
| `ValidationResult.Invalid(IReadOnlyDictionary<string, string[]> errors)` | Several errors by field. An empty dictionary throws `ArgumentException` |

<<< @/../samples/DocSamples/Validation.cs#result-members{csharp}

Field names are whatever the validator wrote. Use one convention (the C# member path such as `ShipTo.PostalCode` is a good one) so callers can match errors to fields.

### Validators for several messages

A validator for an interface applies to every message that implements it. The interface must derive from `IMessage`. This replaces the "generic validator with constraints" of earlier designs: a generic validator class (`Validator<TMessage>`) is not supported and is reported as SNW0003.

<<< @/../samples/DocSamples/Validation.cs#shared-validator{csharp}

### Validators versus before hooks and resource authorizers

Validation checks the message itself: shape, ranges, formats, allowed values. Rules about the current state of data belong in a before hook, which runs after the behaviors, immediately before the handler. Rules about who owns a resource belong in an `IResourceAuthorizer<TMessage>`.

| Rule | Where |
|---|---|
| Quantity between 1 and 20 | `IValidator<T>` |
| Country is one we ship to (from configuration) | `IValidator<T>` |
| SKU exists in the catalog (read-only reference data) | `IValidator<T>` is acceptable |
| Cart is still open | Before hook returning `HookResult.Invalid` |
| Order is not yet shipped | Before hook returning `HookResult.Invalid` |
| Caller owns the order | `IResourceAuthorizer<T>` |

A validator that calls a database on every request adds latency to every dispatch and can still race with concurrent writes. Keep validators fast and free of side effects. There is no transaction around validation or the hooks.

<<< @/../samples/DocSamples/Validation.cs#before-hook{csharp}

<<< @/../tests/DocSamples.Tests/ValidationTests.cs#test-before-hook{csharp}

A resource authorizer runs after validation, so it only sees a valid message. Return `NotFound` for "own resource" checks so the response does not reveal that the resource exists:

<<< @/../samples/DocSamples/Validation.cs#resource-authorizer{csharp}

<<< @/../tests/DocSamples.Tests/ValidationTests.cs#test-resource-authorizer{csharp}

See [middleware](/guide/handlers/middleware) for hooks.

### Third-party validation libraries

Sinew has no dependency on FluentValidation or similar libraries. To use one, write an ordinary closed validator for each message that calls the library and converts its errors into a `ValidationResult`. An open-generic adapter over every message is not possible, because generic validator classes are not supported.

### Attribute validation with Sinew.Validation

`Sinew.Validation` is backed by `Microsoft.Extensions.Validation` (MIT, Microsoft), which it references at 10.0.x for `net10.0` and 11.0.0 for `net11.0`. Your messages and validators look the same on both targets.

| | .NET 10 | .NET 11 |
|---|---|---|
| `Microsoft.Extensions.Validation` API | Experimental resolver API (diagnostic ASP0029) | Reshaped API (`IValidatableTypeInfo`, `ValidationError`) |
| Warnings in your build | None from Sinew: the package's `buildTransitive` props suppress ASP0029 in consumer projects | None |
| Nested records, collections, `IValidatableObject` | Yes | Yes |

The package suppresses the single diagnostic ASP0029 in every project that references it, because a message marked `[ValidatableType]` does not compile warning-free on .NET 10 otherwise. That also hides ASP0029 for any other experimental call in those projects. Messages that are not marked fail closed: the validator throws `InvalidOperationException` naming the type, instead of letting the message through unvalidated.

You must call `AddValidation()` yourself in the project that declares the messages. Its source generator intercepts that call, so Sinew cannot make it for you. Validation-related behaviour of the package is not yet measured under Native AOT; the generated metadata is source-generated, and the sample in this repository does not use it.

## Failure mapping

| Caller | Validation failure becomes |
|---|---|
| `dispatcher.TrySendAsync` | `DispatchResult<T>` with `Failure = FailureKind.Invalid`; `Problem.Code` is `validation-failed` and `Problem.Errors` holds the field errors |
| `dispatcher.SendAsync` | `DispatchFailedException` with `Kind = FailureKind.Invalid` and the same `Problem` |
| `dispatcher.StreamAsync` | `DispatchFailedException` from the first `MoveNextAsync`; the handler never starts |

`DispatchProblem.Status` is 400 for `Invalid`. `TrySendAsync` avoids exceptions on the expected failure path, and should be used when invalid input is common:

<<< @/../samples/DocSamples/Validation.cs#try-send{csharp}

## Failure behaviour

| Situation | Result |
|---|---|
| A validator returns errors | The pipeline stops; no resource authorizer, behavior, hook or handler runs |
| A before hook returns `HookResult.Invalid` | The handler does not run; the caller sees `Invalid` with the hook's detail |
| Validation and the before hook both fail | Validation wins, because it runs first |

## Limits and non-goals

- Attributes on a message are ignored unless you add `Sinew.Validation`. It works over `Microsoft.Extensions.Validation`; the message needs `[ValidatableType]` and the host calls `AddValidation()`.
- Validators stop at the first failing validator (see above).
- The HTTP binding returns 400 with a problem whose `errors` map holds the validator's errors: see [HTTP endpoints](/guide/http).
- Events have no validation stage. A message that arrives from a transport reaches its `IEventHandler<T>` without running validators, so check the message in the handler. See [consumer lifecycle](/guide/messaging/consumer-lifecycle) for the checks the consumer itself makes.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| Attributes such as `[Required]` have no effect | `Sinew.Validation` is not added | Add the package, `[ValidatableType]`, `AddValidation()` and `AddSinewAttributeValidation()`, and a validator class |
| A second validator's errors never show | Validators stop at the first that fails | Merge the rules into one validator |
| Validator throws `InvalidOperationException` | Its dependency is not registered | Register the service the validator takes |

## Security considerations

Validation runs after the access check, so a caller who may not use the route cannot probe your rules. Error messages go back to the caller: do not put secrets or internal detail in them.

## Compare and choose

Use validation for the shape of a message. Use a before hook for a check that needs the caller or loaded data. Use a [resource authorizer](/guide/security/access) for ownership.

## Related

- [Middleware](/guide/handlers/middleware)
- [Error handling](/guide/handlers/error-handling)
- [HTTP bindings](/guide/http)
- [Quarantine](/guide/durability/quarantine)
- [Supported .NET versions](/introduction/target-frameworks)
