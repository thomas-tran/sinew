---
title: "Tutorial 2: Add the pipeline"
description: Add a timing behavior and a before hook to the shop from tutorial 1, then prove the order of the pipeline and a validation failure with tests.
type: tutorial
area: dispatch
verified: 20cad23
---

# Tutorial 2: Add the pipeline

::: info Status
Built. Tested on .NET 10 and .NET 11: behaviors, before hooks, validation and `Sinew.Testing`. Every block is compiled in `samples/DocSamples` or run in `tests/DocSamples.Tests`. Not verified: use outside this repository. Not built: after-commit hooks and a unit of work ([middleware](/guide/handlers/middleware)).
:::

In [tutorial 1](/introduction/getting-started) you wrote handlers. Here you add the rest of the dispatch pipeline around them without touching a handler. It takes about 15 minutes.

## What you will build

| Piece | Where it runs | What it does |
|---|---|---|
| `Timing` behavior | Around every route in a namespace | Records how long each route took |
| `CancelOrder` before hook | Just before the handler | Refuses to cancel a shipped order |
| Validator | Before behaviors | Returns field errors instead of calling the handler |

## Prerequisites

- Tutorial 1 done. This tutorial extends the same shop as it is in `samples/DocSamples` (`GettingStarted.cs`), where every block below is compiled and tested; its product type is `Product` where tutorial 1 has `ProductDto`.
- A route is one message type and its handler. [Handlers and the pipeline](/guide/handlers/) explains the rest.

## 1. Write a behavior

A behavior wraps the rest of the route. It is an open generic class and calls `next` to continue.

<<< @/../samples/DocSamples/Middleware.cs#timing{csharp}

## 2. Apply it to a namespace

One assembly attribute applies the behavior to every route whose message is in the namespace. `Order` decides nesting: the lowest number is outermost.

<<< @/../samples/DocSamples/Middleware.cs#apply-behavior{csharp}

## 3. Add a before hook

A before hook needs no registration. The generator finds it and adds it to the route of the message it names.

<<< @/../samples/DocSamples/Middleware.cs#cancel-hooks{csharp}

## 4. Check the order with a test

<<< @/../tests/DocSamples.Tests/MiddlewareTests.cs#test-behavior-order{csharp}

### Checkpoint

Run `dotnet test tests/DocSamples.Tests -c Release`. The test passes and asserts this order for one `PlaceOrder` (the middle entry is the fraud-check behavior from the [middleware page](/guide/handlers/middleware)):

```text
timing:enter
tenant-audit:enter:acme
fraud-check
tenant-audit:exit
timing:exit
```

## 5. Check a validation failure

Validation runs before behaviors and hooks, so an invalid command never reaches them.

<<< @/../tests/DocSamples.Tests/ValidationTests.cs#test-invalid{csharp}

### Checkpoint

The test passes. `TrySendAsync` returned `FailureKind.Invalid` with the error for `ShipTo.PostalCode`, and no handler ran.

## What you learned

- The pipeline stages are fixed: telemetry, admission, access, validation, resource authorization, behaviors, before hooks, handler, after hooks, finally hooks.
- You add behavior by writing a class, not by editing handlers.
- A test through `Sinew.Testing` proves the order.

## Next steps

- Concepts: [handlers and the pipeline](/guide/handlers/), [validation](/guide/handlers/validation).
- Guide: [middleware](/guide/handlers/middleware), [error handling](/guide/handlers/error-handling).
- Next tutorial: [Reliable messaging with the outbox](/tutorials/reliable-messaging-with-the-outbox).
