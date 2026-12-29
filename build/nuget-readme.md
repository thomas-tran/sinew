# Sinew

**The connective tissue for event-driven .NET services.** Secure by default. Reliable when things fail. Checked when you build.

Sinew is an open-source library for .NET 10 or later: a MediatR alternative with a transactional outbox for event-driven messaging. It connects the three parts every service has: the requests coming in, the business code that handles them, and the events going out to other services. You write a message and its handler. Sinew checks the caller, validates the input, runs the handler, and, if the handler raised an event, stores it with your data and delivers it once.

| Sinew handles | So you no longer write |
|---|---|
| **Who may call what.** Every operation states its allowed callers, enforced on every path in. | Authorization checks copied into each endpoint, and the one endpoint that forgot. |
| **Events that must not be lost.** Saved with your data in one transaction, delivered after the commit, handled once. | An `if (saved) publish()` that drops the event when the process crashes between the two lines. |
| **Wiring that cannot break at run time.** Routing is generated when you build. | Startup scanning, and a "no handler registered" error found in production. |

## Get started

```
dotnet add package Sinew --prerelease
```

```csharp
[Access(Policy = "Orders.Place", Callers = CallerKinds.User)]
public sealed record PlaceOrder(string Sku, int Quantity) : ICommand<OrderReceipt>;
```

That attribute is the whole access rule. A caller who is not a user, or who fails the `Orders.Place` policy, is refused before your handler runs. A message without the attribute cannot be called from outside the process: closed unless you open it.

## Why teams choose it

- **One simple model:** `SendAsync`, `PublishAsync`, and `TrySendAsync`, which returns denied, invalid or not found as a value that maps to an HTTP response.
- **Mistakes fail the build:** a missing or duplicate handler is a compile error.
- **Access you can audit:** every route and its rule is written to a manifest that `sinew manifest check` compares in CI.
- **AI agents are their own kind of caller,** under the same rules as users and services.
- **Transactional outbox and inbox** with PostgreSQL, EF Core and Azure Cosmos DB stores, and Azure Service Bus, Azure Storage Queues, Azure Event Hubs, RabbitMQ and in-memory transports.
- **Native AOT** verified on .NET 10 for the core, messaging, PostgreSQL, Storage Queues and ASP.NET Core packages.
- **Migrate from MediatR** one project at a time with `Sinew.Compat.MediatR`.
- **Apache-2.0,** with no paid tier, no licence key and no commercial dependencies.

## Packages

Start with `Sinew`. Add `Sinew.AspNetCore`, `Sinew.Validation`, `Sinew.Testing`, `Sinew.Messaging`, a store (`Sinew.Store.PostgreSql`, `Sinew.Store.EntityFrameworkCore`, `Sinew.Store.CosmosDb`) and a transport (`Sinew.Transport.AzureServiceBus`, `Sinew.Transport.AzureStorageQueues`, `Sinew.Transport.AzureEventHubs`, `Sinew.Transport.AzureFunctions`, `Sinew.Transport.RabbitMq`, `Sinew.Transport.InMemory`) as you need them. `Sinew.ClaimCheck.AzureBlob`, `Sinew.Hosting.AzureContainerApps` and `Sinew.Hosting.AzureMonitor` are optional. The `sinew` CLI is the `Sinew.Tool` package.

## Status

Sinew 1.1.0-rc.1 is a release candidate of 1.1. The latest stable release is 1.0.0. Read the release notes before you upgrade: some messages that 1.0.0 handled without an access check are now denied. A 1.x release adds public API and removes none. The Azure packages were tested against emulators, Azurite and fakes, not a real subscription; one outside security review has been done, not a dedicated cryptography review. The full list of what is built and verified is in the repository.

## Learn more

- Documentation: https://thomas-tran.github.io/sinew/
- Getting started: https://thomas-tran.github.io/sinew/introduction/getting-started
- Source, issues and release notes: https://github.com/thomas-tran/sinew
