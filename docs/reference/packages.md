---
title: Package reference
description: The Sinew packages that exist in this repository, their target frameworks and the dependencies each one declares.
type: reference
area: operations
verified: 5457b84
---

# Package reference

::: info Status
Built. Tested on .NET 10 and .NET 11. Checked against the `src/**/*.csproj` files at 5457b84 by `docs/scripts/check-reference.mjs`, which fails when a package named here has no project or a packable project has no row. The latest stable version is 1.0.0; 1.1.0-rc.2 is a release candidate of the next minor version. Packages that are designed but have no project are not listed here; they are on the roadmap.
:::

## Target frameworks

| Item | Value |
|---|---|
| Runtime packages | `net10.0` and `net11.0` (the `SinewTargetFrameworks` property; `net11.0` is added when a .NET 11 SDK is installed) |
| `Sinew.Abstractions` | The same two, plus `netstandard2.0` |
| `Sinew.Tool` | `net10.0` only |
| `Microsoft.Extensions.*` versions | 10.x on `net10.0`, 11.x on `net11.0` (`Directory.Packages.props`) |
| Generator and analyzers | One `netstandard2.0` analyzer set shipped inside `Sinew`, not a separate package |

See [target frameworks](/introduction/target-frameworks).

## Which packages do I need?

| Project | Reference |
|---|---|
| Contracts shared with other services | `Sinew.Abstractions` |
| Feature module (messages, handlers) | `Sinew` |
| Module that publishes, consumes or runs sagas | `Sinew` and `Sinew.Messaging` |
| Web host | `Sinew.AspNetCore`, a store, a transport |
| Worker host | `Sinew.Messaging`, a store, a transport |
| Tests | `Sinew.Testing` |
| Transport or store adapter tests | `Sinew.Testing.Conformance` |
| DataAnnotations validation | `Sinew.Validation` |
| CI manifest gate | `Sinew.Tool` (as a .NET tool) |

## Core packages

| Package | Targets | Contents | Package dependencies |
|---|---|---|---|
| `Sinew.Abstractions` | `net10.0`, `net11.0`, `netstandard2.0` | Message, handler, dispatcher and caller contracts; attributes | None on `net10.0` and `net11.0`; `System.Threading.Tasks.Extensions` and `Microsoft.Bcl.AsyncInterfaces` on `netstandard2.0` |
| `Sinew` | `net10.0`, `net11.0` | Dispatcher, pipeline, access guard, `CallerContext`, route manifest, source generator, analyzers and code fixes | `Sinew.Abstractions`; `Microsoft.Extensions.DependencyInjection.Abstractions`; `Microsoft.Extensions.Logging.Abstractions` |
| `Sinew.Validation` | `net10.0`, `net11.0` | Validation of messages with DataAnnotations through `Microsoft.Extensions.Validation` | `Sinew`; `Microsoft.Extensions.Validation`; `Microsoft.Extensions.Options` |
| `Sinew.Messaging` | `net10.0`, `net11.0` | Envelope, serializer, transport and store contracts, outbox and relay, consumer, inbox, sagas, scheduling, quarantine service, retention, encryption core, health checks, in-memory store, hosted services | `Sinew.Abstractions`; `Sinew`; `Microsoft.Extensions.DependencyInjection.Abstractions`, `.Logging.Abstractions`, `.Configuration.Abstractions`, `.Diagnostics.Abstractions`, `.Hosting.Abstractions`, `.Diagnostics.HealthChecks.Abstractions`; `System.IO.Hashing` |
| `Sinew.AspNetCore` | `net10.0`, `net11.0` | `MapCommand`, `MapQuery`, `WithIdempotency`, `MapSinewQuarantine`, caller from the authenticated user, also for controllers with `UseSinewCaller`, ProblemDetails mapping, Entra app-only caller check | `Sinew`; `Sinew.Messaging`; framework reference `Microsoft.AspNetCore.App` |
| `Sinew.Interop` | `net10.0`, `net11.0` | The plain-properties wire profile for systems that do not use CloudEvents | `Sinew.Messaging` |
| `Sinew.Compat.MediatR` | `net10.0`, `net11.0` | MediatR-shaped interfaces in the `MediatR` namespace, mapped onto Sinew. It does not reference MediatR: remove the `MediatR` package when you add this one | `Sinew`; `Microsoft.Extensions.DependencyInjection.Abstractions` |

## Transports

| Package | Targets | Contents | Package dependencies |
|---|---|---|---|
| `Sinew.Transport.InMemory` | `net10.0`, `net11.0` | In-process transport for tests and development | `Sinew.Messaging` |
| `Sinew.Transport.AzureStorageQueues` | `net10.0`, `net11.0` | Azure Storage Queues transport | `Sinew.Messaging`; `Azure.Storage.Queues`; `Microsoft.Extensions.DependencyInjection.Abstractions`, `.Logging.Abstractions`, `.Diagnostics.Abstractions` |
| `Sinew.Transport.AzureServiceBus` | `net10.0`, `net11.0` | Azure Service Bus transport | `Sinew.Messaging`; `Azure.Messaging.ServiceBus`; `Azure.Identity`; `Microsoft.Extensions.DependencyInjection.Abstractions`, `.Logging.Abstractions`, `.Diagnostics.Abstractions`, `.Hosting.Abstractions` |
| `Sinew.Transport.AzureEventHubs` | `net10.0`, `net11.0` | Azure Event Hubs transport. New in `1.1.0-rc.1` | `Sinew.Messaging`; `Azure.Messaging.EventHubs.Processor`; `Azure.Identity`; `Microsoft.Extensions.DependencyInjection.Abstractions`, `.Logging.Abstractions` |
| `Sinew.Transport.RabbitMq` | `net10.0`, `net11.0` | RabbitMQ transport (AMQP 0-9-1). New in `1.0.0-rc.2` | `Sinew.Messaging`; `RabbitMQ.Client`; `Microsoft.Extensions.DependencyInjection.Abstractions`, `.Logging.Abstractions`, `.Diagnostics.Abstractions` |
| `Sinew.Transport.AzureFunctions` | `net10.0`, `net11.0` | Azure Functions isolated-worker adapter for a Service Bus trigger | `Sinew.Messaging`; `Sinew.Transport.AzureServiceBus`; `Microsoft.Azure.Functions.Worker.Extensions.ServiceBus`; `Microsoft.Extensions.DependencyInjection.Abstractions`, `.Logging.Abstractions` |

See [Transports](/guide/transports/). There is no durable local transport.

## Stores

| Package | Targets | Contents | Package dependencies |
|---|---|---|---|
| `Sinew.Store.PostgreSql` | `net10.0`, `net11.0` | PostgreSQL message store (outbox, inbox, saga state, leases) | `Sinew.Messaging`; `Npgsql` |
| `Sinew.Store.EntityFrameworkCore` | `net10.0`, `net11.0` | EF Core message store over the SQL Server and PostgreSQL EF Core providers | `Sinew.Messaging`; `Microsoft.EntityFrameworkCore.Relational` |
| `Sinew.Store.CosmosDb` | `net10.0`, `net11.0` | Azure Cosmos DB message store. New in `1.1.0-rc.1` | `Sinew.Messaging`; `Microsoft.Azure.Cosmos`; `Newtonsoft.Json` (its build requires it); `Azure.Identity`; `Microsoft.Extensions.DependencyInjection.Abstractions`, `.Hosting.Abstractions` |

The in-memory store is part of `Sinew.Messaging`. See [Stores](/guide/stores/).

## Providers

| Package | Targets | Contents | Package dependencies |
|---|---|---|---|
| `Sinew.Messaging.KeyVault` | `net10.0`, `net11.0` | Azure Key Vault key provider for message encryption | `Sinew.Messaging`; `Azure.Security.KeyVault.Keys`; `Azure.Identity`; `Microsoft.Extensions.DependencyInjection.Abstractions`, `.Logging.Abstractions`, `.Configuration.Abstractions`, `.Diagnostics.Abstractions`, `.Hosting.Abstractions` |
| `Sinew.ClaimCheck.AzureBlob` | `net10.0`, `net11.0` | Azure Blob Storage store for large payloads ([claim check](/guide/durability/claim-check)). New in `1.1.0-rc.1` | `Sinew.Messaging`; `Azure.Storage.Blobs`; `Azure.Identity`; `Microsoft.Extensions.DependencyInjection.Abstractions`, `.Hosting.Abstractions` |

## Hosting

| Package | Targets | Contents | Package dependencies |
|---|---|---|---|
| `Sinew.Hosting.AzureContainerApps` | `net10.0`, `net11.0` | `UseAzureContainerApps`, `MapSinewProbes` ([guide](/guide/cloud/azure-container-apps)). New in `1.1.0-rc.1` | `Sinew.Messaging`; the ASP.NET Core shared framework |
| `Sinew.Hosting.AzureMonitor` | `net10.0`, `net11.0` | `AddSinewAzureMonitor` ([guide](/guide/cloud/azure-monitor)). New in `1.1.0-rc.1` | `Sinew`; `Azure.Monitor.OpenTelemetry.Exporter`; `OpenTelemetry.Extensions.Hosting` |

## Testing and tooling

| Package | Targets | Contents | Package dependencies |
|---|---|---|---|
| `Sinew.Testing` | `net10.0`, `net11.0` | `TestHost`, `FakeDispatcher`, `TestCaller`, `MessageLog` | `Sinew`; `Microsoft.Extensions.DependencyInjection`; `Microsoft.Extensions.Hosting.Abstractions` |
| `Sinew.Testing.Conformance` | `net10.0`, `net11.0` | Abstract conformance test classes for transport and store adapters | `Sinew.Messaging`; `xunit.v3.extensibility.core`; `xunit.v3.assert`; `Microsoft.Extensions.TimeProvider.Testing` |
| `Sinew.Tool` | `net10.0` | The `sinew` command: `manifest`, `manifest check`, `explain`, `topology`, `topology check`, `environment check`, `quarantine list|show|replay|discard` | `Sinew`, `Sinew.Messaging`; reads assemblies with `System.Reflection.Metadata` and does not load them. A project target is built first |

`Sinew.Testing` does not depend on a test framework. `Sinew.Testing.Conformance` depends on xUnit v3 because its base classes are xUnit test classes.

## Projects that are not packages

| Project | Why it is not a package |
|---|---|
| `Sinew.Generators` | Shipped inside `Sinew` (`IsPackable` is false) |
| `Sinew.Analyzers` | Same |
| `Sinew.Analyzers.CodeFixes` | Same |

## Versioning

| Item | Rule |
|---|---|
| Version | MinVer from git tags with the prefix `v`; all packages in a release share one version |
| API compatibility | `PublicAPI.Shipped.txt` per package; package validation against the latest published release, set by `SinewApiBaselineVersion` in `build/Packaging.props` |
| Licence | Apache-2.0 |

## Related

- [Supported .NET versions](/introduction/target-frameworks)
- [Configuration reference](/reference/configuration)
- [Transports](/guide/transports/)
- [Stores](/guide/stores/)
