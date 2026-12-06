# Getting started

This walk-through builds a small shop service in a console project: a product query, an order command with validation, a local event that reserves stock, and a test. It takes about 15 minutes. Every C# block on this page is included from `samples/DocSamples` or `tests/DocSamples.Tests`, which build in CI and whose tests run the behaviour described here.

::: info Status
Stage 1 of the design is implemented: the dispatcher, pipeline, source generator and `Sinew.Testing`. HTTP bindings, the outbox, Kafka, Azure Service Bus, EF Core stores and Aspire are designed but not built, so this page does not use them; [what is planned](#what-is-not-available-yet) is at the end. For the full list read [stage status](https://github.com/thomas-tran/sinew/blob/main/docs/engineering/stages.md).
:::

## What you will build

| Piece | Kind | How it is reached |
|---|---|---|
| `GetProduct` | Query | `dispatcher.SendAsync` |
| `PlaceOrder` | Command with a validator and an access policy | `dispatcher.SendAsync` or `TrySendAsync` |
| `OrderPlaced` | Local event (`IEvent`) | `dispatcher.PublishAsync`, handled in the same call |
| `ReserveStockOnOrderPlaced` | Event handler | Generated, nothing to register |

## Prerequisites

- .NET 10 SDK or later. Everything here also builds on .NET 11; see [target frameworks](/introduction/target-frameworks).
- A clone of the repository. The `Sinew` packages have not been published to NuGet yet (the release workflow has never run), so a project references the source projects.

## 1. Create the project

Reference the `Sinew` project and, as an analyzer, the generator project. This is part of the project file of `samples/DocSamples`:

<<< @/../samples/DocSamples/DocSamples.csproj#project{xml}

`Sinew` contains the dispatcher. The generator runs during build, finds your handlers, writes the code that calls them and writes an `Add{Name}Module()` method that registers them in DI. There is no assembly scanning at runtime, so the service stays Native AOT and trimming compatible. `{Name}` is the assembly name, so this project gets `AddDocSamplesModule()`. With the NuGet package, `<SinewModuleName>` in the project file chooses another name; that property reaches the generator through the package's build props, which a direct project reference like this one does not import.

## 2. Add the data

The sample keeps products and stock in memory so that it needs no database. The handlers below depend on these classes through their constructors, so replacing them with a database-backed version does not change the handlers.

<<< @/../samples/DocSamples/GettingStarted.cs#data{csharp}

## 3. Write the GetProduct query

A use case is two types: the message and its handler.

<<< @/../samples/DocSamples/GettingStarted.cs#query{csharp}

The result type is nullable because an unknown SKU is a normal outcome. The handler's result type must match the query's exactly (apart from nullable annotations). If it does not, the build fails with SNW0001 (no handler for `GetProduct`) instead of failing at runtime.

`[Access(Callers = CallerKinds.All)]` lets every kind of caller dispatch this query. A message with no `[Access]` is internal: it can be dispatched only in-process and only with a caller set. A message with `[Access]` is checked on every dispatch, and the check fails closed. For example, a policy name with no registered `IAccessPolicyEvaluator` denies the call.

## 4. Write the PlaceOrder command, its event and its validator

<<< @/../samples/DocSamples/GettingStarted.cs#command{csharp}

`PlaceOrder` names the policy `Orders.Place` and allows user and system callers. The handler publishes `OrderPlaced`, and `PublishAsync` returns after every handler of the event has run. A missing product is reported as an expected failure by throwing `DispatchFailedException`; callers see `FailureKind.NotFound` from `TrySendAsync`.

Validation is a pipeline stage that runs before the handler. A validator returns the errors by field name:

<<< @/../samples/DocSamples/GettingStarted.cs#validator{csharp}

An event can have any number of handlers, in any project. Each is found by the generator:

<<< @/../samples/DocSamples/GettingStarted.cs#event-handler{csharp}

The policy evaluator answers the question "may this caller use `Orders.Place`?". A real service would call its authorization system; the sample allows the one policy it knows:

<<< @/../samples/DocSamples/GettingStarted.cs#policy{csharp}

## 5. Wire it up and run it

<<< @/../samples/DocSamples/GettingStarted.cs#wiring{csharp}

You call `AddSinew()` and one `Add{Name}Module()` per project that has handlers. A generated `AddSinew()` that registers the modules of every referenced project is not built yet.

An entry adapter such as an HTTP binding would create a scope per request and set the verified caller once. No such adapter exists yet, so a program sets the caller itself, and the only caller it can create is `CallerContext.System(reason)`, whose reason is required and audited:

<<< @/../samples/DocSamples/GettingStarted.cs#run{csharp}

Running it prints:

```text
Product: Desk lamp at 29.99
Order 0199c3a2-5f0e-7d41-9a3b-6c1f2e8d7a10 total 59.98
Quantity 0: Invalid - Quantity must be at least 1.
```

The order ID differs on every run. `TrySendAsync` returned the validation failure as a value, with the message from the validator under the field name `Quantity`; `SendAsync` would have thrown a `DispatchFailedException` with the same information.

## 6. Write a test

`Sinew.Testing` runs the real pipeline (admission, access, validation, hooks, behaviors) and records every message dispatched through it. It has no store or transport, because Sinew has none yet; your services come from the test's own registrations.

<<< @/../tests/DocSamples.Tests/GettingStartedTests.cs#test-host{csharp}

<<< @/../tests/DocSamples.Tests/GettingStartedTests.cs#test-place-order{csharp}

<<< @/../tests/DocSamples.Tests/GettingStartedTests.cs#test-invalid{csharp}

Run them with `dotnet test`. For a handler-only unit test, construct the handler with a `FakeDispatcher` and assert on `Sent` and `Published`. The [testing guide](/guide/testing) covers the rest of `Sinew.Testing`.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| Build error SNW0001 on `PlaceOrder` | No handler, or the handler's result type differs from the command's | Add `ICommandHandler<PlaceOrder, OrderReceipt>` with the same result type |
| Build error SNW0002 | Two handlers for one command or query | Remove one |
| Dispatch fails with `no-caller-context` | The scope has no caller | Set one: `ICallerContextAccessor.Set(...)` |
| Dispatch fails with `no-policy-evaluator` | `[Access(Policy = ...)]` and no `IAccessPolicyEvaluator` registered | Register one |
| Dispatch fails with `caller-kind-not-allowed` | The caller's kind is not in `[Access(Callers = ...)]` | Allow the kind, or dispatch as another caller |

## What is not available yet

The first version of this walk-through went further: HTTP endpoints, an outbox, Kafka and Azure Service Bus, EF Core and Aspire. None of that exists in the code, so none of it is on this page's compiled path. The shape the design aims for is below. It is fenced as `text` on purpose: it is not code you can run.

```text
// Planned, not yet available: Sinew.AspNetCore
app.MapQuery<GetProduct>("/products/{sku}");   // GET
app.MapCommand<PlaceOrder>("/orders");         // POST, with ProblemDetails on failure

// Planned, not yet available: Sinew.Messaging, transports, stores
{ "Sinew": { "Transports": { "events": { "Provider": "Kafka" } }, "Routes": { "orders.*": "events" } } }
```

| Planned | Needs | Status |
|---|---|---|
| HTTP bindings, user callers from tokens | `Sinew.AspNetCore` | Not built |
| Outbox, integration events, remote commands | `Sinew.Messaging`, a store | Not built |
| Kafka, Azure Service Bus, in-memory transport | Transport packages | Not built |
| EF Core unit of work, `[Transactional]`, `[Idempotent]` | `Sinew.Store.EntityFrameworkCore` | Not built |
| Aspire hosting, `dotnet sinew explain` | `Sinew.Aspire`, `Sinew.Tool` | Not built |
| Generated `AddSinew()` that needs no per-project call | Generator | Not built |

## Next steps

- Learn each handler interface: [handlers](/guide/handlers/).
- Add timing, caching or checks around handlers: [middleware](/guide/handlers/middleware).
- Reject bad input: [validation](/guide/handlers/validation).
- React to things that happened: [events](/guide/handlers/events).
- Learn the vocabulary: [concepts](/introduction/concepts).

## Related

- [Concepts](/introduction/concepts)
- [Configuration](/guide/configuration)
- [HTTP bindings](/guide/http)
- [Durability and the outbox](/guide/durability/)
- [Hosting with Aspire](/guide/hosting)
- [Testing](/guide/testing)
