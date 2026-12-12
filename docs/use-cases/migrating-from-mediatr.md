---
title: "Use case: Migrating from MediatR"
description: Move a MediatR shop to Sinew with a package swap and eight changed lines, then move routes to native interfaces one at a time.
type: guide
area: introduction
verified: 5457b84
---

# Use case: Migrating from MediatR

::: info Status
Built. Tested on .NET 10 and .NET 11: `Sinew.Compat.MediatR`, with tests in `tests/Sinew.Compat.MediatR.Tests` and the program in `samples/Migration.FromMediatR`, whose `Shop.cs` was built against MediatR 12.5.0 and against Sinew with the same output. Not built: `Send(object)`, streaming, pre- and post-processors, exception handlers and actions, custom notification publishers, Native AOT for the compatibility package. Statements about MediatR come from its public documentation and were not re-checked here.
:::

See also [Migrating from MediatR](/introduction/from-mediatr), which has the complete list of what compiles and what does not; this page is the short walkthrough.

## Understand the use case

You have a service where requests, handlers, notifications and behaviors run through MediatR. You want Sinew's build-time wiring, access rules and, later, the outbox, without rewriting every handler on day one.

Sinew keeps the MediatR model, so you migrate in two moves: swap the package so the code compiles on Sinew's dispatcher, then move routes to native interfaces as you touch them. The [migration guide](/introduction/from-mediatr) has the complete inventory, mapping and list of differences. This page walks the shop example and records the decisions.

## What you will build

| Piece | Result |
|---|---|
| A shop with a request, a notification with two handlers and two behaviors | Runs unchanged on `Sinew.Compat.MediatR` |
| Registration | `AddSinew` plus one generated module call |
| A caller per scope | Required, because Sinew denies a dispatch with no caller |

## Prerequisites

- A solution on MediatR 12.x (the sample was checked against 12.5.0).
- Read [what does not compile](/introduction/from-mediatr#what-does-not-compile) and search your code for those members.

## Build it

1. Replace the package reference. The compatibility package cannot sit next to MediatR in one project.

   ```xml
   <PackageReference Include="Sinew.Compat.MediatR" Version="1.0.0-rc.2" />
   ```

   Inside this repository the sample uses a project reference instead, so it builds against the source; your project uses the package.

2. Replace `AddMediatR` with `AddSinew`, keep the behaviors in the same order, and call the generated module.

   <<< @/../samples/Migration.FromMediatR/Program.cs#registration{csharp}

3. Give each scope a caller and resolve `IMediator` from the scope.

   <<< @/../samples/Migration.FromMediatR/Program.cs#scope-and-caller{csharp}

4. Leave the handlers alone. This file is unchanged from the MediatR version.

   <<< @/../samples/Migration.FromMediatR/Shop.cs#request-handler{csharp}

   <<< @/../samples/Migration.FromMediatR/Shop.cs#notification{csharp}

   <<< @/../samples/Migration.FromMediatR/Shop.cs#behavior{csharp}

5. Move one route at a time to native interfaces, as in [tutorial 1](/introduction/getting-started), then remove the compatibility package when no file imports `MediatR`.

## Design decisions and alternatives

| Decision | Chosen | Alternative | Why |
|---|---|---|---|
| Migration path | Package swap, then native routes | Rewrite all handlers first | The code keeps compiling at every step |
| Handler discovery | Build-time generator | Assembly scan | A missing or duplicate handler is a build error (`SNW0001`, `SNW0002`) |
| Caller | Required in every scope | Anonymous dispatch | Sinew fails closed; migrated requests have no `[Access]` and stay internal |
| Behaviors | One `MediatRPipeline<,>` running your chain | Re-implement each as a native behavior | Order is kept; native behaviors can come later |
| Staying on MediatR | Not a Sinew decision | Keep MediatR | Choose from [choosing Sinew](/introduction/choosing) |

Records: [dispatcher and pipeline design](/design/dispatcher-and-pipeline), [ADR S2](/adr/S2-struct-next-pipeline), [ADR P1](/adr/P1-public-api-shape-rules-for-1-0).

## See it in action

```powershell
dotnet run -c Release --project samples/Migration.FromMediatR
```

Expected result, abridged (the order ID differs on every run):

```text
Command that publishes a notification:
  [log] Handling PlaceOrder
  Reserved 2 x SKU-1 for order <id>.
  Confirmation email queued for order <id>.
  [log] Handled PlaceOrder
  Order <id> total 498.00
...
Rejected by the validation behavior:
  [log] Handling PlaceOrder
  ArgumentException: Quantity must be at least 1. (Parameter 'request')
```

The failure demo is the last block: the validation behavior rejects quantity 0 and the exception reaches the caller. The differences that most often change a test are handler lifetime, notification order (type-name order, not registration order) and where a logging behavior sits relative to access and validation. No performance claim is made.

## Limits and what is not built

- The members listed under [what does not compile](/introduction/from-mediatr#what-does-not-compile) are the whole known gap.
- The compatibility package is not Native AOT compatible, and Sinew does not claim it.
- Migrated requests are internal. Exposing one over HTTP or a broker means moving it to a native route with `[Access]`.

## Next steps

- [Migration guide](/introduction/from-mediatr) for the full mapping.
- [Handlers](/guide/handlers/), [middleware](/guide/handlers/middleware) and [testing](/guide/testing).
- [Reliable order placement](/use-cases/reliable-order-placement) when you want the outbox.
