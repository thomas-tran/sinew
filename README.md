<p align="center"><img src="https://raw.githubusercontent.com/thomas-tran/sinew/develop/docs/public/sinew-logo.png" alt="Sinew" width="360"></p>

<h3 align="center">The connective tissue for event-driven .NET services.</h3>

<p align="center">Secure by default. Reliable when things fail. Checked when you build.</p>

<p align="center">
<a href="https://github.com/thomas-tran/sinew/actions/workflows/ci.yml"><img src="https://github.com/thomas-tran/sinew/actions/workflows/ci.yml/badge.svg?branch=develop" alt="CI"></a>
<a href="https://github.com/thomas-tran/sinew/blob/develop/LICENSE"><img src="https://img.shields.io/badge/licence-Apache--2.0-blue" alt="Apache-2.0"></a>
<img src="https://img.shields.io/badge/.NET-10%2B-512BD4" alt=".NET 10 or later">
<img src="https://img.shields.io/badge/Native%20AOT-dispatch%20and%20messaging-2ea44f" alt="Native AOT: verified for a listed set of packages on .NET 10 and .NET 11, not the EF Core store">
<img src="https://img.shields.io/badge/stable-1.0.0-2ea44f" alt="Latest stable version 1.0.0">
</p>

<p align="center">
<a href="https://thomas-tran.github.io/sinew/"><b>📖 Official documentation</b></a> ·
<a href="https://thomas-tran.github.io/sinew/introduction/getting-started">Get started</a> ·
<a href="https://thomas-tran.github.io/sinew/concepts/">Concepts</a> ·
<a href="https://thomas-tran.github.io/sinew/tutorials/">Tutorials</a> ·
<a href="https://thomas-tran.github.io/sinew/use-cases/migrating-from-mediatr">Migrate from MediatR</a>
</p>

---

## Meet Sinew

Sinew is an open-source library for .NET 10 or later that replaces MediatR-style in-process dispatch and adds event-driven messaging: a transactional outbox and inbox, sagas, and transports for RabbitMQ, Azure Service Bus and Azure Storage Queues. It is Apache-2.0, with no licence key.

In your body, sinew is the tissue that connects muscle to bone. It carries the load so the rest can move.

**Sinew the library does the same job for a .NET service.** It connects the three parts every service has: the requests coming in, the business code that handles them, and the events going out to other services. Your code stays small and focused on the business. Sinew carries the load around it:

| | What Sinew does | What you would otherwise write |
|---|---|---|
| 🔒 | **Who may call what.** Every operation states its allowed callers, and Sinew enforces it on every path in. | Authorization checks copied into each endpoint, and the one endpoint that forgot. |
| 📬 | **Events that must not be lost.** Events are saved with your data in one transaction, delivered after the commit, and handled once. | An `if (saved) publish()` that drops the event when the process crashes between the two lines. |
| 🧱 | **Wiring that cannot break at run time.** The routing is generated when you build, so a missing handler is a compile error. | Startup scanning, and a "no handler registered" error found in production. |

Sinew is open source under Apache-2.0, runs on .NET 10 or later, and has no paid tier or licence key.

## What you get

**Developers get**

- **One simple model.** Write a message and a handler. Call it with `SendAsync` or `PublishAsync`. That is the whole programming model.
- **Errors you can see coming.** Missing or duplicate handlers fail the build. Denied and invalid calls come back from `TrySendAsync` as values that map straight to HTTP responses.
- **Tests without a server.** Run any handler as any kind of caller with `Sinew.Testing`.
- **A way off MediatR.** The calls look the same, and [`Sinew.Compat.MediatR`](https://thomas-tran.github.io/sinew/use-cases/migrating-from-mediatr) lets you move one project at a time.

**Engineering leaders get**

- **Access you can audit.** Every route and its rule is written to one manifest file. In CI, `sinew manifest check` compares it with the committed copy and can fail the build when a change widens access.
- **Control over AI agents.** Agents are their own kind of caller, so you can let one read orders but not refund them, under the same rules as users and services.
- **Reliability built in, not rebuilt by each team.** The transactional outbox and inbox ship in the library.
- **No licence risk.** Apache-2.0, and no commercial or source-available dependencies.
- **Lean deployments.** Native AOT is verified on .NET 10 and .NET 11 for the core, messaging, PostgreSQL, Storage Queues and ASP.NET Core packages.

## One line of security

```csharp
[Access(Policy = "Orders.Place", Callers = CallerKinds.User)]
public sealed record PlaceOrder(string Sku, int Quantity) : ICommand<OrderReceipt>;
```

That attribute is the whole access rule. A caller who is not a user, or who fails the `Orders.Place` policy, is refused before your handler runs, whether the call came from HTTP, a queue or another handler. A message without the attribute cannot be called from outside the process at all: **closed unless you open it.**

## Try it

Sinew is on NuGet. The program below uses `CreateSystemScope`, which 1.0.0 does not have, so it installs the release candidate `1.1.0-rc.2`. In an empty folder, with the .NET 10 SDK:

```shell
mkdir GettingStarted
cd GettingStarted
dotnet new console --framework net10.0
dotnet add package Sinew --version 1.1.0-rc.2
dotnet add package Microsoft.Extensions.DependencyInjection --version 10.0.16
```

A message with an access rule, its validator and its handler, from [samples/GettingStarted](https://github.com/thomas-tran/sinew/tree/develop/samples/GettingStarted) (`Shop.cs`, usings left out; `Catalogue`, `GetProduct`, `OrderPlaced` and `SamplePolicies` are in the same file):

```csharp
[Access(Policy = "Orders.Place", Callers = CallerKinds.User | CallerKinds.System)]
public sealed record PlaceOrder(string Sku, int Quantity) : ICommand<OrderReceipt>;

public sealed class PlaceOrderValidator : IValidator<PlaceOrder>
{
    public ValueTask<ValidationResult> ValidateAsync(PlaceOrder message, CancellationToken ct) =>
        new(message.Quantity > 0
            ? ValidationResult.Valid
            : ValidationResult.Invalid(nameof(PlaceOrder.Quantity), "Quantity must be at least 1."));
}

public sealed class PlaceOrderHandler(Catalogue catalogue, IDispatcher dispatcher) : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
    {
        var product = catalogue.Find(command.Sku)
            ?? throw new DispatchFailedException(new DispatchProblem(FailureKind.NotFound, "unknown-sku", $"No product with SKU {command.Sku}.", null));

        var orderId = Guid.NewGuid();
        await dispatcher.PublishAsync(new OrderPlaced(orderId, command.Sku, command.Quantity), ct);
        return new OrderReceipt(orderId, product.Price * command.Quantity);
    }
}
```

Register it and call it, from the same sample's `Program.cs` (usings left out). A call needs a caller: this program is its own entry point, so it runs as the system caller, which the access rule above allows. A web host sets the verified user instead.

```csharp
// AddGettingStartedModule() is generated from the handlers in this project.
var services = new ServiceCollection()
    .AddSingleton<Catalogue>()
    .AddSingleton<IAccessPolicyEvaluator, SamplePolicies>()
    .AddSinew()
    .AddGettingStartedModule();

await using var provider = services.BuildServiceProvider(validateScopes: true);

// An entry adapter creates a scope per request and sets the verified caller once. This program is its own entry.
await using (var scope = provider.CreateSystemScope("sample-startup"))
{
    var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();

    var product = await dispatcher.SendAsync(new GetProduct("SKU-1"));
    Console.WriteLine($"Product: {product?.Name} at {product?.Price:F2}");

    var receipt = await dispatcher.SendAsync(new PlaceOrder("SKU-1", 2));
    Console.WriteLine($"Order {receipt.OrderId} total {receipt.Total:F2}");

    var invalid = await dispatcher.TrySendAsync(new PlaceOrder("SKU-1", 0));
    Console.WriteLine($"Quantity 0: {invalid.Failure} - {invalid.Problem?.Errors?[nameof(PlaceOrder.Quantity)][0]}");
}
```

The [getting started tutorial](https://thomas-tran.github.io/sinew/introduction/getting-started) builds this program from an empty folder and shows what it prints. Its code is compiled by the build. Other complete programs: [samples/OutboxShop](https://github.com/thomas-tran/sinew/tree/develop/samples/OutboxShop) (an order and its event saved in one transaction) and [samples/ShopApi](https://github.com/thomas-tran/sinew/tree/develop/samples/ShopApi) (ASP.NET Core).

## How it works

<p align="center"><img src="https://raw.githubusercontent.com/thomas-tran/sinew/develop/docs/public/diagrams/sinew-architecture.svg" alt="Sinew architecture: build-time source generator and route manifest; run-time callers through a generated dispatch pipeline; handler saves data and events in one transaction; a fenced relay delivers them to a consumer with an inbox." width="900"></p>

1. **At build time**, a source generator writes the routes, the DI registration and a manifest of who can call what. CI compares the manifest with the committed copy.
2. **At run time**, every call goes through the same generated pipeline, whether it comes from HTTP, your own code or a queue. Access is checked before validation, and the handler runs last.
3. **For messaging**, the handler saves its data and the outgoing event in one transaction. A relay sends the event, and the receiver's inbox makes sure it is handled once.

## What is different about it

Each of these exists in Sinew's code today. [Feature parity](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/feature-parity.md) compares what Sinew builds with other libraries.

| Advantage | What it means for you |
|---|---|
| Access rule on every route, with caller kinds for users, services and AI agents | Security is enforced where the work happens, whatever the call came through. |
| Route manifest checked in CI | Nobody widens access to a sensitive operation without it showing up in review. |
| Fenced outbox relay | A paused relay cannot mark messages as sent after another has taken over. |
| Content check on received messages | A reused message ID with different content is rejected, not dropped as a duplicate. |
| Conformance test kits for stores and transports | Your own adapters are held to the same tests as the built-in ones. |
| Expected failures as values | Denials and validation errors are normal results that map to HTTP problem responses. |

## Features

**In-process dispatch**
- `SendAsync` and `PublishAsync`, plus `TrySendAsync` that returns expected failures (denied, invalid, not found, conflict) as values that map to HTTP problem responses.
- Commands, queries, events and streaming queries; pipeline behaviors and before, after and finally hooks; handler lifetimes; generic handlers.
- A pipeline generated per message type.
- Build-time diagnostics for missing, duplicate or unusable handlers, and an analyzer with a code fix for blocking on async calls.

**Security and governance**
- Access rules on every route, caller kinds for users, services, workloads, devices and AI agents, and resource checks such as "does this customer own this order".
- A route manifest and the `sinew` CLI (`manifest`, `manifest check`, `explain`) so CI flags any change that widens access.
- Operator endpoints and `sinew quarantine` to list, replay or discard the messages a service parked, behind an authorization policy you name.
- Validation through `Microsoft.Extensions.Validation` or your own validators.

**Durable messaging**
- Transactional outbox: `PublishAsync` saves integration events in your transaction.
- A relay with fencing, so a paused relay cannot mark messages as sent after another takes over.
- An inbox that runs each message once and rejects a reused message ID with different content.
- Lightweight sagas with timeouts, and delayed delivery.
- PostgreSQL and EF Core stores, in-memory, Azure Storage Queues, Azure Service Bus and RabbitMQ transports, with conformance test kits for writing your own.

**Integration**
- ASP.NET Core endpoints from messages (`MapCommand`, `MapQuery`) with caller identity from the request, and the same identity for MVC controllers and your own endpoints (`UseSinewCaller`).
- Traces through `ActivitySource` and metrics through `Meter`, both OpenTelemetry-ready, for dispatch and messaging.
- An instruction file and `llms.txt` so AI coding assistants use the current API ([guide](https://thomas-tran.github.io/sinew/guide/ai-assistants)).

## Packages

<details>
<summary>23 packages. Start with <code>Sinew</code>; add the others as you need them.</summary>

| Package | Purpose |
|---|---|
| `Sinew` | Dispatcher, pipeline, source generator and analyzers in one reference |
| `Sinew.Abstractions` | Message, handler and caller contracts for shared libraries (also `netstandard2.0`) |
| `Sinew.Testing` | Test host, fake dispatcher and test callers |
| `Sinew.AspNetCore` | Endpoints from messages, caller identity from HTTP |
| `Sinew.Validation` | Validation through `Microsoft.Extensions.Validation` |
| `Sinew.Messaging` | Outbox, relay, inbox consumer, sagas, `AddSinewMessaging` |
| `Sinew.Store.PostgreSql` | PostgreSQL message store |
| `Sinew.Store.EntityFrameworkCore` | Message store joined to your `DbContext` (SQL Server and PostgreSQL) |
| `Sinew.Store.CosmosDb` | Azure Cosmos DB message store. New in `1.1.0-rc.1` |
| `Sinew.Compat.MediatR` | MediatR-shaped API over the dispatcher, for migration |
| `Sinew.Interop` | Plain-property wire profile for partner systems |
| `Sinew.Transport.InMemory` | In-process transport for development and tests |
| `Sinew.Transport.AzureServiceBus` | Azure Service Bus transport: queues, topics and subscriptions, managed identity, native duplicate detection and dead-lettering, scheduled delivery, sessions, existing-topology mode |
| `Sinew.Transport.AzureFunctions` | Azure Functions isolated-worker adapter: runs the consumer pipeline for a Service Bus trigger message and settles through `ServiceBusMessageActions` |
| `Sinew.Transport.AzureStorageQueues` | Azure Storage Queues transport: low cost, no topics, ordering or dead-letter queue, 48 KiB messages |
| `Sinew.Transport.AzureEventHubs` | Azure Event Hubs transport. New in `1.1.0-rc.1` |
| `Sinew.Transport.RabbitMq` | RabbitMQ transport: durable and quorum queues, fan-out exchanges, TTL retry queues, dead-letter queue, single-active-consumer ordering. New in `1.0.0-rc.2` |
| `Sinew.Messaging.KeyVault` | Azure Key Vault key provider for message encryption: data keys wrapped by a Key Vault key, managed identity only, bounded key cache. Tested against a fake, not a real vault |
| `Sinew.ClaimCheck.AzureBlob` | Sends payloads that are too large for the broker through Azure Blob Storage. New in `1.1.0-rc.1` |
| `Sinew.Hosting.AzureContainerApps` | Shutdown inside the grace period, relay names and health probes in Azure Container Apps. New in `1.1.0-rc.1` |
| `Sinew.Hosting.AzureMonitor` | Traces, metrics and logs to Application Insights with one call. New in `1.1.0-rc.1` |
| `Sinew.Testing.Conformance` | Test kits for custom stores and transports |
| `Sinew.Tool` | The `sinew` CLI: route manifest, `explain`, messaging topology, environment check and quarantine commands |

</details>

## Status and limits

`1.0.0` is the latest stable release, on NuGet with 18 packages. `1.1.0-rc.2` is a release candidate of the next minor version, with 23 packages ([release notes](https://github.com/thomas-tran/sinew/releases/tag/v1.1.0-rc.2)). A 1.x release adds public API and removes none. `1.0.0-rc.1.1` and `1.0.0-rc.1.2` reached NuGet only in part: do not use them.

What you should know before adopting it:

- Azure Service Bus and Storage Queues were tested against the official emulator and Azurite, not a real Azure subscription. RabbitMQ was tested against a single-node container, not a cluster or a managed broker. Event Hubs and Cosmos DB were tested against their emulators. The Key Vault provider was tested against a fake, and the Container Apps and Azure Monitor packages never ran in Azure.
- One outside security review has been done (December 2026, not a dedicated cryptography review), and packages are not author-signed (nuget.org adds its repository signature, and each release has a build provenance attestation).
- The [OWASP Top 10 page](https://github.com/thomas-tran/sinew/blob/develop/docs/guide/security/owasp-top-10.md) is a self-assessment, not a certification.
- There are no messaging throughput figures yet. The only recorded numbers are dispatch time and allocation on one named machine, in [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md#performance).
- Not built: Kafka, AWS and Google Cloud transports, a DynamoDB store, a monitoring UI.

[Stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md) lists everything that is built, verified and not verified.

## Learn more

The full documentation is at **[thomas-tran.github.io/sinew](https://thomas-tran.github.io/sinew/)**.

| Start here | |
|---|---|
| [What is Sinew](https://thomas-tran.github.io/sinew/introduction/what-is-sinew) | The idea, the vocabulary, and when to choose it |
| [Getting started](https://thomas-tran.github.io/sinew/introduction/getting-started) | Your first message, handler and test, in a few minutes |
| [Concepts](https://thomas-tran.github.io/sinew/concepts/) | Messages, handlers, the pipeline, the security model, the outbox and inbox, sagas |
| [Tutorials](https://thomas-tran.github.io/sinew/tutorials/) | Build reliable messaging, a saga across services, and a service on Azure queues |
| [Guides](https://thomas-tran.github.io/sinew/guide/) | Task-by-task help for HTTP, testing, stores, transports, security and operations |
| [Choosing Sinew](https://thomas-tran.github.io/sinew/introduction/choosing) | How it compares, and migration from MediatR and Wolverine |

## Build from source

```powershell
dotnet build -c Release
dotnet test --solution Sinew.slnx -c Release
```

The PostgreSQL integration tests need Docker. To run the docs locally: `npm --prefix docs ci; npm --prefix docs run dev`.

## Contributing, security and licence

See [CONTRIBUTING.md](https://github.com/thomas-tran/sinew/blob/develop/CONTRIBUTING.md) and [SECURITY.md](https://github.com/thomas-tran/sinew/blob/develop/SECURITY.md). The name and logo are covered by the [trademark policy](https://github.com/thomas-tran/sinew/blob/develop/TRADEMARKS.md). Sinew is licensed under [Apache-2.0](https://github.com/thomas-tran/sinew/blob/develop/LICENSE), with no commercial or source-available dependencies. Runtime and shipped dependencies are MIT, Apache-2.0, BSD or MPL-2.0 (or Microsoft first-party under MIT-equivalent terms). Test-only tooling from Microsoft under its own licence is allowed and listed with a justification in [dependency-licences.md](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/dependency-licences.md).
