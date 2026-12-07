# Target frameworks: .NET 10 and .NET 11

Every Sinew runtime package targets both `net10.0` and `net11.0` with an identical public API, and `Sinew.Abstractions` also targets `netstandard2.0` so message contracts can be shared with older services. This page explains the rules, what differs between the two runtimes, how to set up your projects, and how to move a service from .NET 10 to .NET 11.

::: info Status
Sinew is a proposed design. The rules below are the design's commitments for version 1.x.
:::

## Quick answer

| Your project targets | What you reference | What you get |
|---|---|---|
| `net10.0` | Any Sinew package | The full feature set, built against `Microsoft.Extensions.*` 10.x |
| `net11.0` | Any Sinew package | The same API and behaviour, built against `Microsoft.Extensions.*` 11.x, with .NET 11 improvements used internally |
| `net10.0;net11.0` (a library) | Any Sinew package | Both, with no `#if` needed for Sinew APIs |
| `netstandard2.0` (a contracts library) | `Sinew.Abstractions` only | Message interfaces and attributes, for sharing contracts with older services. Handler and behavior interfaces need `net10.0` or `net11.0` |
| `net8.0`, `net9.0`, .NET Framework | `Sinew.Abstractions` only, through `netstandard2.0` | Contracts only; these services exchange messages over a transport and do not run the Sinew pipeline |

## The rules

| Rule | Design |
|---|---|
| Targets | Runtime packages target `net10.0;net11.0`. `Sinew.Abstractions` also targets `netstandard2.0`, so message contracts can be shared with older services that only exchange messages over a transport, as `MediatR.Contracts` allows |
| One public API | The public API is identical on both targets and is checked by a public-API analyzer per target. You can move a service from .NET 10 to .NET 11 without code changes |
| Dependencies | `Microsoft.Extensions.*` 10.x on `net10.0` and 11.x on `net11.0`, chosen per target inside each package |
| Source generator | One generator and analyzer assembly, built against the Roslyn version in the .NET 10 SDK, so it loads in both the .NET 10 and .NET 11 SDKs and in Visual Studio 2026. Generated code uses only C# 14 features, so it compiles for both targets. It is tested under both SDKs |
| .NET 11 improvements | Used internally where they help, without changing the API |
| Differences on .NET 10 | The `Sinew.Validation` package uses the experimental `Microsoft.Extensions.Validation` API. Closed-hierarchy contracts rely on generated polymorphism configuration. Everything else behaves the same |
| CI matrix | Every pull request builds and tests both targets: unit tests and the conformance kit. The Native AOT and trimmed publishes of the samples run on `net10.0` only; there is no Native AOT run on `net11.0` yet. Benchmarks report results per target |
| Support | Both targets are supported until Microsoft ends support: November 2028 for both .NET 10 (LTS) and .NET 11 (STS). .NET 12 (LTS) is added when it is released |

## Which runtime should your service use?

Both are fully supported by Sinew until November 2028, so choose on the same grounds you would without it:

- **.NET 10 (LTS)** if your organisation standardises on LTS releases, or if a dependency you rely on has not yet shipped for .NET 11.
- **.NET 11 (STS)** if you want the runtime improvements now. Because .NET 11's support ends at the same time as .NET 10's, choosing it does not shorten your support window.

A fleet can mix both. The envelope and store schemas are versioned separately from the packages and the runtime, so a .NET 10 producer and a .NET 11 consumer exchange messages without any special handling.

## Project setup

### A service

Target one runtime. Nothing Sinew-specific is needed in the project file.

```xml
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>   <!-- or net11.0 -->
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Sinew" Version="1.0.0" />
    <PackageReference Include="Sinew.AspNetCore" Version="1.0.0" />
  </ItemGroup>
</Project>
```

### A shared library that contains handlers

Libraries used by services on both runtimes can multi-target. The generator runs once per target framework, and the generated code is the same.

```xml
<PropertyGroup>
  <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
</PropertyGroup>
```

### A contracts library for older services

When a service on .NET 8, .NET 9 or .NET Framework consumes your integration events over a broker, put the message records in a contracts project that targets `netstandard2.0` and references only `Sinew.Abstractions`.

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>netstandard2.0;net10.0</TargetFrameworks>
    <LangVersion>14</LangVersion>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Sinew.Abstractions" Version="1.0.0" />
  </ItemGroup>
</Project>
```

```csharp
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(
    [property: OrderingKey] Guid OrderId,
    Guid CustomerId,
    IReadOnlyList<OrderLine> Lines,
    decimal Total) : IIntegrationEvent;
```

::: tip Records on netstandard2.0
Positional records and `init` accessors compile for `netstandard2.0` only if the compiler can find `System.Runtime.CompilerServices.IsExternalInit`. Add an internal polyfill class with that name to the contracts project, or a polyfill package. `required` members need additional polyfill attributes; plain positional records avoid them.
:::

The older service does not run the Sinew pipeline. It reads the CloudEvents envelope that Sinew writes, through its own broker client or framework, and deserializes the payload into the shared record. Keep contracts free of runtime dependencies so this stays possible.

### SDK selection

To build `net11.0` you need the .NET 11 SDK; it also builds `net10.0`. The .NET 10 SDK builds `net10.0` only. Pin the SDK per repository with `global.json`:

```json
{
  "sdk": {
    "version": "11.0.100",
    "rollForward": "latestFeature"
  }
}
```

The generator loads in either SDK and in Visual Studio 2026, so developers on different SDKs see the same analyzer findings.

### Language version

The C# compiler picks the default language version from the target framework: C# 14 for `net10.0` and C# 15 for `net11.0`. The code Sinew generates uses only C# 14 features, so it compiles under either. Your own code can use C# 15 features in projects that target only `net11.0`; a library that multi-targets both must stay within C# 14 for shared source, or use `#if NET11_0_OR_GREATER`.

## What differs between .NET 10 and .NET 11

The public API and observable behaviour are the same. Three things differ internally.

| Area | On .NET 10 | On .NET 11 | What you do |
|---|---|---|---|
| Validation (`Sinew.Validation`) | Uses the experimental `Microsoft.Extensions.Validation` API (diagnostic ASP0029) | Uses the reshaped API (`ValidationError`, service provider on the context) | Nothing; `IValidator<TMessage>`, DataAnnotations and validation attributes look the same on both |
| Polymorphic contracts | The generator emits the polymorphism configuration in the source-generated `System.Text.Json` context | The codec uses System.Text.Json's support for C# 15 union types and closed hierarchies | Nothing for hierarchies the generator recognises; see below |
| Async pipeline | Standard async state machines | Runtime-async improvements to `ExecutionContext` capture benefit the pipeline automatically | Nothing; benchmarks report both |

### Validation on .NET 10

`Microsoft.Extensions.Validation` is experimental on .NET 10 and stable but reshaped on .NET 11. Sinew puts its own `IValidator<TMessage>` interface in front of it so your validators are identical on both targets:

```csharp
public sealed record AddToCart(Guid CartId, [property: Required, StringLength(32)] string Sku, [property: Range(1, 99)] int Quantity)
    : ICommand;
```

`[ValidatableType]` is part of the experimental API on .NET 10, so a message that uses it raises ASP0029. The `Sinew.Validation` package ships a `buildTransitive` props file that suppresses that one diagnostic in the projects that reference it; it does not suppress anything else. If you prefer not to suppress it, write `IValidator<TMessage>` classes by hand. Whether to keep the adapter or generate validators on .NET 10 stays open and depends on how much the experimental API changes in 10.0.x servicing.

### Closed message hierarchies

A message family that crosses the wire as one contract, such as the changes to a cart that an analytics service consumes, is easiest to declare as an abstract base record with sealed derived records in the same assembly. The generator treats it as closed and configures polymorphic serialization on both targets, without hand-written `[JsonDerivedType]` lists:

```csharp
[Message("cart.cart-changed", Version = 1)]
public abstract record CartChanged([property: OrderingKey] Guid CartId) : IIntegrationEvent;

public sealed record CartLineAdded(Guid CartId, string Sku, int Quantity) : CartChanged(CartId);
public sealed record CartLineRemoved(Guid CartId, string Sku) : CartChanged(CartId);
```

On .NET 11 the codec also understands C# 15 union types and closed hierarchies natively. Those language features are available only in projects that target `net11.0`, so do not use them in contracts that must also build for `net10.0` or `netstandard2.0`.

## Native AOT and trimming

Native AOT and trimming are verified on .NET 10 for these packages: Sinew, Sinew.Abstractions, Sinew.Messaging, Sinew.Transport.InMemory, Sinew.Store.PostgreSql, Sinew.Transport.AzureStorageQueues and Sinew.AspNetCore. Each was published with Native AOT and run by a sample in this repository (`samples/GettingStarted`, `samples/MessagingAot`, `samples/ShopApi`), with warnings as errors. Not verified: .NET 11, the Azure Service Bus transport, the Azure Functions adapter, the Key Vault provider, Sinew.Interop and Sinew.Validation. The EF Core store does not support Native AOT. Which paths were checked is in [Production hardening](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md#production-hardening). In your service:

```xml
<PropertyGroup>
  <PublishAot>true</PublishAot>
</PropertyGroup>
```

Adapters are compile-time package references; there is no runtime assembly loading, so trimming does not remove handlers or transports. If AOT publish reports a warning from Sinew code on either target, treat it as a framework defect.

## Moving a service from .NET 10 to .NET 11

1. Install the .NET 11 SDK and update `global.json`.
2. Change `<TargetFramework>` from `net10.0` to `net11.0`.
3. Update `Microsoft.Extensions.*`, ASP.NET Core and EF Core package references to 11.x. Sinew already selects 11.x dependencies for `net11.0`.
4. Build. There are no Sinew API changes to make; analyzer findings are the same as before.
5. Run your tests, including `TestHost` tests, and an AOT publish if you use it.
6. Deploy as a normal rolling upgrade. Messages, outbox rows and saga state written by the .NET 10 version are read by the .NET 11 version unchanged, and the reverse holds during the rollout.

To move back, reverse the steps. Nothing in the store or on the wire depends on the runtime version.

## Support policy

| Item | Policy |
|---|---|
| Versioning | Semantic versioning. Each release targets every .NET version Microsoft still supports, from .NET 10 on |
| Sinew 1.x | Ships for `net10.0` and `net11.0`, both supported by Microsoft until November 2028 |
| New .NET versions | .NET 12 is added in a minor release when it ships |
| Dropping a target | Only in a major release, after Microsoft support for that target ends |
| Wire compatibility | Envelope and store schemas are versioned separately from packages; every release reads the previous major version's messages |
| Store schema | Changes ship as idempotent scripts and EF Core migrations and never require downtime |
| Deprecation | Announced one major version ahead, with analyzer warnings |

## Limits

- `netstandard2.0` covers contracts only. The dispatcher, messaging, transports and stores need `net10.0` or `net11.0`.
- C# 15 features in your own code tie that project to `net11.0`.
- Supporting both targets adds roughly 10% to the framework's test and release effort; that cost is the platform team's, not yours.

## Related

- [Getting started](/introduction/getting-started)
- [Messages and contracts](/guide/messages)
- [Validation](/guide/handlers/validation)
- [Packages](/reference/packages)
- [Versioning and compatibility design](/design/versioning-and-compatibility)
- [Source generator design](/design/source-generator)
