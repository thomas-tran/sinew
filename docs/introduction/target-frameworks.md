---
title: "Supported .NET versions"
description: Which .NET versions Sinew supports, which are tested, what is verified on each, and how to set up and move projects between them.
type: concept
area: introduction
verified: 5457b84
---

# Supported .NET versions

::: info Status
Built. Tested on .NET 10 and .NET 11 (the whole solution builds and its tests pass on both, locally with SDK 11.0.100 and in CI). Native AOT and trimming were published and run on net10.0 and net11.0 (`samples/MessagingAot` and `samples/ShopApi`, locally on Windows and in the Linux CI job). Not verified: Native AOT on macOS. The support policy is in [SUPPORT.md](https://github.com/thomas-tran/sinew/blob/develop/SUPPORT.md).
:::

Every Sinew runtime package targets `net10.0` and `net11.0` with the same public API. `Sinew.Abstractions` also targets `netstandard2.0` so message contracts can be shared with older services.

## Definition

A **target framework** is the .NET version a project builds for. Sinew multi-targets `net10.0;net11.0` and checks that both expose one public API.

## Context

Sinew supports .NET 10 and later. Builds on later versions are supported as they are tested; today the tested versions are .NET 10 and .NET 11. The generator is built against the Roslyn in the .NET 10 SDK, so it loads in the .NET 10 and later SDKs. A build with only the .NET 10 SDK builds `net10.0` only: `Directory.Build.props` adds `net11.0` only when the .NET 11 SDK is installed.

## Concepts

### Which package targets what

| Package set | Targets |
|---|---|
| `Sinew.Abstractions` | `net10.0`, `net11.0`, `netstandard2.0` |
| Every other runtime package | `net10.0`, `net11.0` |
| `Sinew.Tool` | `net10.0` |

Handler, behavior and dispatcher types need `net10.0` or later. A `netstandard2.0` contracts library gets the message interfaces, attributes, handler interfaces and `IDispatcher`.

### Dependencies

`Microsoft.Extensions.*` is 10.x on `net10.0` and 11.x on `net11.0`, chosen per target inside each package.

### Differences between the runtimes

The public API and the documented behaviour are the same. `Sinew.Validation` sits on `Microsoft.Extensions.Validation`, which is experimental on .NET 10 (diagnostic `ASP0029`); the package's `buildTransitive` props suppress that one diagnostic in projects that reference it, and nothing else. Other differences are not documented because none were found.

### Native AOT and trimming

| Package or sample | Claim | Evidence |
|---|---|---|
| `Sinew`, `Sinew.Abstractions` | AOT compatible | `samples/GettingStarted`, `samples/GenericHandlers` |
| `Sinew.Messaging`, `Sinew.Transport.InMemory`, `Sinew.Store.PostgreSql`, `Sinew.Transport.AzureStorageQueues` | AOT compatible and trimmable | `samples/MessagingAot` |
| `Sinew.AspNetCore` | AOT compatible | `samples/ShopApi`, published in CI |
| `Sinew.Store.EntityFrameworkCore` | Not claimed (EF Core does not support it) | None |
| `Sinew.Validation`, Service Bus, Functions, Event Hubs, Cosmos DB, claim-check and Azure hosting packages, `Sinew.Compat.MediatR`, `Sinew.Testing` | Not claimed | None |

The `AotClaimTests` test fails when a package claims AOT without a run behind it. Not covered by the runs: code paths the samples do not reach (sagas, scheduling, idempotency, health checks, the Key Vault and configuration key providers).

## How it works

1. Restore picks the `net10.0` or `net11.0` assets of each package.
2. The generator runs once per target framework and emits the same code.
3. Locked restore (`RestoreLockedMode`) is on in CI when the .NET 11 SDK is present. A restore with only the .NET 10 SDK rewrites lock files without the `net11.0` graph, so do not commit lock files from such a restore.

## Using it

A service targets one runtime:

```xml
<PropertyGroup>
  <TargetFramework>net10.0</TargetFramework>
</PropertyGroup>
```

A shared library that contains handlers may multi-target:

```xml
<PropertyGroup>
  <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
</PropertyGroup>
```

A contracts library for older services references only `Sinew.Abstractions` and targets `netstandard2.0;net10.0`. Positional records and `init` accessors need a polyfill for `System.Runtime.CompilerServices.IsExternalInit` on `netstandard2.0`. The older service does not run the Sinew pipeline. Which wire profile it can read is described in [wire profiles and interop](/guide/messaging/wire-profiles-and-interop).

## Configuration

| Setting | Where | Effect |
|---|---|---|
| `SinewTargetFrameworks` | `Directory.Build.props` (repository build) | `net10.0`, plus `net11.0` when the .NET 11 SDK is installed |
| `global.json` | repository | Pins the SDK; this repository uses 10.0.100 with `rollForward: latestMajor` |
| `PublishAot` | your project | Native AOT publish |

## Behaviour under failure

| Failure | What you see | What you do |
|---|---|---|
| Locked restore with only the .NET 10 SDK | `NU1004` | Install the .NET 11 SDK, or restore unlocked locally |
| AOT publish warning from a package marked as AOT compatible | A trim or AOT warning | Report it as a defect. A warning from a package marked "Not claimed" is expected |

## Security considerations

None specific to the target framework. Keep the SDK and runtime patched; Sinew does not patch them.

## Limits and non-goals

- `netstandard2.0` covers contracts only.
- `net8.0`, `net9.0` and .NET Framework are not targeted.
- Native AOT was not tried on macOS. The runs listed above were on Windows and Linux.

## Operations

Move a service from .NET 10 to .NET 11 by installing the .NET 11 SDK, changing `TargetFramework`, updating `Microsoft.Extensions.*`, ASP.NET Core and EF Core to 11.x, building and running your tests. Sinew has no API change between the two; this move has not been tested against a deployed service. The envelope and store schema versions do not depend on the runtime.

## Compare and choose

.NET 10 is LTS; .NET 11 is STS. Choose as you would without Sinew.

## Related

- [Getting started](/introduction/getting-started)
- [Packages](/reference/packages)
- [Support and versions](/guide/support)
- [Versioning and compatibility design](/design/versioning-and-compatibility)
