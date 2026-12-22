---
title: Analyzer reference
description: Every Sinew diagnostic ID that the generator and analyzers report today, with severity, meaning and code fix.
type: reference
area: operations
verified: 5457b84
---

# Analyzer reference

::: info Status
Built. Tested on .NET 10 and .NET 11. The generator and analyzers ship inside the `Sinew` package. Checked against `src/Sinew.Generators/Diagnostics.cs` and `src/Sinew.Analyzers` at 5457b84 by `docs/scripts/check-reference.mjs`, which fails when an ID named here is not defined in code. Rules that were designed and are not built are not listed.
:::

## Diagnostics

All diagnostics use the category `Sinew`.

| ID | Severity | Title | Reported when | Code fix | Reported by |
|---|---|---|---|---|---|
| `SNW0001` | Error | Message has no handler | A command or query has no handler class | Generate handler stub | Generator |
| `SNW0002` | Error | Command or query has more than one handler | Two or more handlers exist for one command or query | None | Generator |
| `SNW0003` | Error | Type cannot be used by generated code | A type implementing a Sinew contract is private, protected, nested in a generic type, or is a generic validator, authorizer or hook | None | Generator |
| `SNW0004` | Error | Handler is for a message that is never dispatched | A handler handles an abstract type or an interface, which routing by runtime type never reaches | None | Generator |
| `SNW0005` | Error | Singleton handler depends on a scoped service | A handler marked as a singleton takes a scoped service in its constructor | None | Generator |
| `SNW0006` | Warning | HandlerLifetime has no effect on this type | `[HandlerLifetime]` is on a type that implements no handler contract | None | Generator |
| `SNW0007` | Error | Generic handler cannot be closed | A generic handler cannot be used, for example its constraints cannot be satisfied | None | Generator |
| `SNW0008` | Warning | Generic handler is never used | No closed message type the handler can handle appears in the project source | None | Generator |
| `SNW0009` | Warning | Transient handler is disposable | A transient handler implements `IDisposable` or `IAsyncDisposable`, so a long-lived scope collects one instance per dispatch | None | Generator |
| `SNW0011` | Error | Behavior type is not valid | A type named as a behavior is not an open generic with two type parameters implementing `IBehavior<TMessage, TResult>` or `IStreamBehavior<TQuery, TItem>` over its own parameters in that order | None | Generator |
| `SNW0012` | Error | Behavior cannot be applied to this message | A behavior named by `[Use]` has constraints that the message does not satisfy | None | Generator |
| `SNW0016` | Warning | Validator, authorizer or hook has no handler in this project | A validator, resource authorizer or hook is written for a message (or a base type of one) that no handler in the same project handles. It is not registered and never runs. A message declared in the project with no handler at all is SNW0001 instead | None | Generator |
| `SNW0017` | Warning | Behavior is applied to events only | The `Namespace` of an `[assembly: ApplyBehavior]` matches only events in the project, or holds other messages but the behavior's constraints leave it only events. An event route has no behaviors, so the behavior never runs. A behavior without a `Namespace` is not reported, nor is a namespace that matches no message at all | None | Generator |
| `SNW0018` | Error | Contract has more than one batch handler | Two or more classes in the project implement `IBatchHandler<T>` for one contract, and the project does not register `IBatchHandler<T>` for it itself | None | Generator |
| `SNW0201` | Warning | Blocking on async in a handler | A handler, behavior or hook blocks a thread on a task (`.Result`, `.Wait()`, `GetAwaiter().GetResult()`). A task known to be complete is still reported | Convert to await | Analyzer `BlockingOnAsyncAnalyzer` |
| `SNW0601` | Warning | Message with personal data is not encrypted | A message with `[Message]`, or an `IIntegrationEvent`, has a `[PersonalData]` property, on itself, a base type or a type it holds, and neither it nor a base type is `[Encrypted]` | Add [Encrypted] | Analyzer `PersonalDataWithoutEncryptionAnalyzer` |

## Code fixes

| Title | Fixes | Provider | Effect |
|---|---|---|---|
| Generate handler stub | `SNW0001` | `GenerateHandlerStubCodeFixProvider` | Inserts a handler class for the message |
| Convert to await | `SNW0201` | `AwaitInsteadOfBlockingCodeFixProvider` | Rewrites the blocking call as an await |
| Add [Encrypted] | `SNW0601` | `AddEncryptedAttributeCodeFixProvider` | Adds `[Encrypted]` to the message type. The service then needs a key provider to start |

## SNW0018

A batch subscription hands each batch to one handler, so with two the generated module registers neither. Remove one, or register the one to use. The generator recognizes a registration by the text `IBatchHandler<OrderPlaced>` in a call that takes the `IServiceCollection`, for example `services.AddScoped<IBatchHandler<OrderPlaced>, ImportOrders>()`, and then leaves that contract alone: no registration and no diagnostic. It sees only the project it runs in. If another project registers the handler, move that line into this project, or list the ID in `NoWarn` here.

Only classes that the module could register count. A private, protected, file-local or generic batch handler is not reported.

## SNW0601

The rule reports the message once, on its name, and lists the properties. It looks through the properties of the message, of its base types and of the types it holds, list and array elements included, and stops at `System` types. An abstract type is not reported, because only the types that derive from it are sent. A command, query or local event without `[Message]` stays in the process and is not reported.

The rule does not see `encrypt: true` on a registration: the contract can be registered in another project. Add `[Encrypted]` to the type as well, or suppress the rule on that type and say why. Only Sinew's `[PersonalData]` counts; the attribute of the same name in ASP.NET Core Identity does not. See [mark personal data](/guide/security/encryption#mark-personal-data).
