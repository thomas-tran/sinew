---
title: "Getting started"
description: Create a console project, add the Sinew package from NuGet, write a query, a validated command and a local event, and run it.
type: tutorial
area: introduction
verified: 5457b84
---

# Getting started

This tutorial starts in an empty folder and ends with a running program. You create a console project, add Sinew from NuGet, write a product query, an order command with validation and an access rule, and a local event, then run it. It takes about 10 minutes.

::: info Status
Built. Run on 2026-12-29 from an empty folder with a clean package cache against the `Sinew` 1.1.0-rc.1 package on nuget.org (a local pack of the release commit gave the same output before the tag), on Windows, with the .NET 10 SDK (10.0.116) and the .NET 11 SDK (11.0.101), targeting `net10.0`. The two C# files on this page are `samples/GettingStarted/Program.cs` and `Shop.cs`, which CI builds against the source and publishes with Native AOT. Not verified with the package: Linux, macOS and a `net11.0` target.
:::

## Prerequisites

- The .NET 10 SDK, 10.0.100 or later. A later SDK builds the project too, but running it needs the .NET 10 runtime, because the project targets `net10.0`. Sinew also supports `net11.0` ([supported .NET versions](/introduction/target-frameworks)).
- Access to nuget.org.

## 1. Create the project

```shell
mkdir GettingStarted
cd GettingStarted
dotnet new console --framework net10.0
```

The folder name becomes the project and assembly name, `GettingStarted`. The name matters in step 4.

## 2. Add the packages

```shell
dotnet add package Sinew --version 1.1.0-rc.1
dotnet add package Microsoft.Extensions.DependencyInjection --version 10.0.16
```

The version is a release candidate, because the program uses `CreateSystemScope`, which 1.0.0 does not have. `Sinew` contains the dispatcher, the source generator and the analyzers. `Microsoft.Extensions.DependencyInjection` is the service container. A console project does not have one; an ASP.NET Core project does. Use a 10.x version on `net10.0`.

The project file now has these references:

```xml
<ItemGroup>
  <PackageReference Include="Microsoft.Extensions.DependencyInjection" Version="10.0.16" />
  <PackageReference Include="Sinew" Version="1.1.0-rc.1" />
</ItemGroup>
```

## 3. Write the messages and handlers

Create `Shop.cs` with this content:

<<< @/../samples/GettingStarted/Shop.cs{csharp}

Each use case is two types: a message and its handler.

- `GetProduct` is a query. `PlaceOrder` is a command. `OrderPlaced` is a local event (`IEvent`): `PublishAsync` runs every handler of it before it returns.
- `[Access]` says who may dispatch a message. `GetProduct` allows every kind of caller. `PlaceOrder` allows user and system callers that pass the `Orders.Place` policy. A message without `[Access]` is internal: it can be dispatched only in the process. The check fails closed, so a policy with no `IAccessPolicyEvaluator` registered denies the call.
- `SamplePolicies` is that evaluator. A real service would ask its authorization system.
- `PlaceOrderValidator` runs before the handler and returns errors by field name.
- `DispatchFailedException` with `FailureKind.NotFound` reports an expected failure. Callers of `TrySendAsync` get it as a value.

The generator finds the handlers when you build. A handler whose result type differs from its message's fails the build with SNW0001, not at run time.

## 4. Register Sinew and dispatch

Replace the content of `Program.cs`:

<<< @/../samples/GettingStarted/Program.cs{csharp}

`AddSinew()` registers the dispatcher. The generator writes `AddGettingStartedModule()` from the assembly name, and it registers the handlers and the validator of this project. There is no assembly scanning at run time.

Every dispatch needs a caller. In a web service, the endpoints that `Sinew.AspNetCore` maps set the caller from each request. A console program is its own entry point, so it creates its scope with `CreateSystemScope(reason)`. The scope runs as the system caller. The reason is required and goes to the `Sinew.Audit` log category.

## 5. Run it

```shell
dotnet run
```

Output:

```text
Product: Espresso machine at 249.00
Reserved 2 x SKU-1 for order 3eca6ebc-78b7-4443-b187-53b73589bf40.
Order 3eca6ebc-78b7-4443-b187-53b73589bf40 total 498.00
Quantity 0: Invalid - Quantity must be at least 1.
```

The order ID changes on every run. The decimal separator follows your culture.

- The event handler printed its line before the receipt, because `PublishAsync` returned only after it ran.
- `TrySendAsync` returned the validation failure as a value, with the validator's message under `Quantity`. The handler did not run. `SendAsync` would have thrown a `DispatchFailedException` with the same information.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `error CS1061: 'IServiceCollection' does not contain a definition for 'AddGettingStartedModule'` | The assembly is not named `GettingStarted` | Call `Add{AssemblyName}Module()`, or set `<SinewModuleName>GettingStarted</SinewModuleName>` in the project file |
| `error CS1061: 'ServiceProvider' does not contain a definition for 'CreateSystemScope'` | `Sinew` 1.0.0 is installed | Install `1.1.0-rc.1` or later |
| Build error SNW0001 on `PlaceOrder` | No handler, or the handler's result type differs from the command's | Add `ICommandHandler<PlaceOrder, OrderReceipt>` with the same result type |
| Build error SNW0002 | Two handlers for one command or query | Remove one |
| Dispatch fails with `no-caller-context` | The scope has no caller | Create the scope with `CreateSystemScope("reason")` |
| Dispatch fails with `no-policy-evaluator` | `[Access(Policy = ...)]` and no `IAccessPolicyEvaluator` registered | Register one |
| Dispatch fails with `caller-kind-not-allowed` | The caller's kind is not in `[Access(Callers = ...)]` | Allow the kind, or dispatch as another caller |

## Next steps

- Add behaviors, hooks and validation tests: [tutorial 2, add the pipeline](/tutorials/add-the-pipeline). The whole track is on the [tutorials page](/tutorials/).
- Test handlers with `Sinew.Testing`: [testing](/guide/testing).
- Map messages to HTTP endpoints with `Sinew.AspNetCore`: [HTTP](/guide/http).
- Save integration events with your data: [publishing integration events](/guide/messaging/publishing-integration-events).
- Choose the other packages: [packages](/reference/packages).
- Learn the vocabulary: [concepts](/introduction/concepts).
- Build Sinew and run the samples from the repository: [build from source](/introduction/build-from-source).
