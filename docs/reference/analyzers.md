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
| `SNW0201` | Warning | Blocking on async in a handler | A handler, behavior or hook blocks a thread on a task (`.Result`, `.Wait()`, `GetAwaiter().GetResult()`). A task known to be complete is still reported | Convert to await | Analyzer `BlockingOnAsyncAnalyzer` |

## Code fixes

| Title | Fixes | Provider | Effect |
|---|---|---|---|
| Generate handler stub | `SNW0001` | `GenerateHandlerStubCodeFixProvider` | Inserts a handler class for the message |
| Convert to await | `SNW0201` | `AwaitInsteadOfBlockingCodeFixProvider` | Rewrites the blocking call as an await |
