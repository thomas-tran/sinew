<p align="center"><img src="https://raw.githubusercontent.com/thomas-tran/sinew/develop/docs/public/sinew-logo.png" alt="Sinew" width="360"></p>

<h3 align="center">Build event-driven .NET services that are secure by default</h3>

<p align="center">
Commands, queries and events with access control on every route, events that survive a crash,<br>
and a reviewable record of who can call what. Wired at build time, with no assembly scanning and no licence keys.
</p>

<p align="center">
<a href="https://github.com/thomas-tran/sinew/actions/workflows/ci.yml"><img src="https://github.com/thomas-tran/sinew/actions/workflows/ci.yml/badge.svg?branch=develop" alt="CI"></a>
<a href="https://github.com/thomas-tran/sinew/blob/develop/LICENSE"><img src="https://img.shields.io/badge/licence-Apache--2.0-blue" alt="Apache-2.0"></a>
<img src="https://img.shields.io/badge/.NET-10%2B-512BD4" alt=".NET 10 or later">
<img src="https://img.shields.io/badge/Native%20AOT-dispatch%20and%20messaging-2ea44f" alt="Native AOT: verified for a listed set of packages on .NET 10, not the EF Core store">
<img src="https://img.shields.io/badge/status-1.0.0--rc.1-orange" alt="Release candidate 1.0.0-rc.1">
</p>

<p align="center">
<a href="https://thomas-tran.github.io/sinew/">Documentation</a> ·
<a href="https://thomas-tran.github.io/sinew/introduction/getting-started">Get started</a> ·
<a href="https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md">What is built</a> ·
<a href="https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/v1-plan.md">Road to 1.0</a>
</p>

---

## Why Sinew

Every growing service runs into the same three questions. Sinew answers them in the framework, so each team does not have to.

- **Who is allowed to call this?** Each message declares its callers and policy. Users, services and AI agents are separate kinds of caller. The rule is enforced wherever the message comes from, and the full list is written to one file that CI checks on every pull request.
- **Did that event actually go out?** Events are saved in the same database transaction as your data and sent afterwards. A crash in between loses nothing, and the receiver records what it handled, so a resend runs the handler once.
- **Why did this only break in production?** A source generator writes the wiring at build time. A missing or duplicate handler is a compile error, startup does no scanning, and the core, messaging, PostgreSQL, Storage Queues and ASP.NET Core packages publish with Native AOT on .NET 10 ([verified set and limits](https://thomas-tran.github.io/sinew/introduction/target-frameworks#native-aot-and-trimming)).

## How it works

<p align="center"><img src="https://raw.githubusercontent.com/thomas-tran/sinew/develop/docs/public/diagrams/sinew-architecture.svg" alt="Sinew architecture: build-time source generator and route manifest; run-time callers through a generated dispatch pipeline; handler saves data and events in one transaction; a fenced relay delivers them to a consumer with an inbox." width="900"></p>

1. **At build time**, a source generator writes the routes, the DI registration and a manifest of who can call what. CI compares the manifest with the committed copy.
2. **At run time**, every call goes through the same generated pipeline, whether it comes from HTTP, your own code or a queue. Access is checked before validation, and the handler runs last.
3. **For messaging**, the handler saves its data and the outgoing event in one transaction. A relay sends the event, and the receiver's inbox makes sure it is handled once.

## Advantages you get only with Sinew

None of the most used .NET dispatch and messaging libraries documents these ([comparison](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/feature-parity.md)). Each one exists in Sinew's code today.

| Advantage | What it means for you |
|---|---|
| Access rule on every route, with caller kinds for users, services and AI agents | Security is enforced where the work happens, whatever the call came through. |
| Route manifest checked in CI | Nobody widens access to a sensitive operation without it showing up in review. |
| Fenced outbox relay | A paused relay cannot mark messages as sent after another has taken over. |
| Content check on received messages | A reused message ID with different content is rejected, not dropped as a duplicate. |
| Conformance test kits for stores and transports | Your own adapters are held to the same tests as the built-in ones. |
| Expected failures as values | Denials and validation errors are normal results that map to HTTP problem responses. |

## A quick look

A message with an access rule, its handler, the registration call, and a test as any caller are in the [getting started walk-through](https://thomas-tran.github.io/sinew/introduction/getting-started). Every code block there is compiled by the build.

Complete programs: [samples/GettingStarted](https://github.com/thomas-tran/sinew/tree/develop/samples/GettingStarted) (publishes with Native AOT) and [samples/OutboxShop](https://github.com/thomas-tran/sinew/tree/develop/samples/OutboxShop) (an order and its `OrderPlaced` event saved in one PostgreSQL transaction, then delivered once).

## What you get

**In-process dispatch**
- `SendAsync` and `PublishAsync`, plus `TrySendAsync` that returns expected failures (denied, invalid, not found, conflict) as values that map to HTTP problem responses.
- Commands, queries, events and streaming queries; pipeline behaviors and before, after and finally hooks; handler lifetimes; generic handlers.
- A pipeline generated per message type.
- Build-time diagnostics for missing, duplicate or unusable handlers, and an analyzer with a code fix for blocking on async calls.

**Security and governance**
- Access rules on every route, caller kinds for users, services, workloads, devices and AI agents, and resource checks such as "does this customer own this order".
- A route manifest and the `sinew` CLI (`manifest`, `manifest check`, `explain`) so CI flags any change that widens access.
- Validation through `Microsoft.Extensions.Validation` or your own validators.

**Durable messaging**
- Transactional outbox: `PublishAsync` saves integration events in your transaction.
- A relay with fencing, so a paused relay cannot mark messages as sent after another takes over.
- An inbox that runs each message once and rejects a reused message ID with different content.
- Lightweight sagas with timeouts, and delayed delivery.
- PostgreSQL and EF Core stores, in-memory, Azure Storage Queues and Azure Service Bus transports, with conformance test kits for writing your own.

**Integration**
- ASP.NET Core endpoints from messages (`MapCommand`, `MapQuery`) with caller identity from the request.
- Traces through `ActivitySource` and metrics through `Meter`, both OpenTelemetry-ready, for dispatch and messaging.
- An instruction file and `llms.txt` so AI coding assistants use the current API ([guide](https://github.com/thomas-tran/sinew/blob/develop/docs/guide/ai-assistants.md)).

## Measured, not promised

The only recorded numbers (dispatch time and allocation, from one named machine) and the test and coverage status are in [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md#performance). This page makes no performance claim.

## Packages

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
| `Sinew.Compat.MediatR` | MediatR-shaped API over the dispatcher, for migration |
| `Sinew.Interop` | Plain-property wire profile for partner systems |
| `Sinew.Transport.InMemory` | In-process transport for development and tests |
| `Sinew.Transport.AzureServiceBus` | Azure Service Bus transport: queues, topics and subscriptions, managed identity, native duplicate detection and dead-lettering, scheduled delivery, sessions, existing-topology mode |
| `Sinew.Transport.AzureFunctions` | Azure Functions isolated-worker adapter: runs the consumer pipeline for a Service Bus trigger message and settles through `ServiceBusMessageActions` |
| `Sinew.Transport.AzureStorageQueues` | Azure Storage Queues transport: low cost, no topics, ordering or dead-letter queue, 48 KiB messages |
| `Sinew.Messaging.KeyVault` | Azure Key Vault key provider for message encryption: data keys wrapped by a Key Vault key, managed identity only, bounded key cache. Tested against a fake, not a real vault |
| `Sinew.Testing.Conformance` | Test kits for custom stores and transports |
| `Sinew.Tool` | The `sinew` CLI for the route manifest |

Migration guides for teams coming from other dispatch and messaging libraries are in the [documentation](https://thomas-tran.github.io/sinew/introduction/choosing).

## Status

Sinew `1.0.0-rc.1` is the first release candidate and is on NuGet as a pre-release (`dotnet add package Sinew --version 1.0.0-rc.1`, or `--prerelease`). The [release notes](https://github.com/thomas-tran/sinew/releases/tag/v1.0.0-rc.1) list what it contains. The core, messaging (outbox, relay, consumer host, inbox, sagas, scheduling, idempotency, batching, ordered consumption, encryption, quarantine, retention), the PostgreSQL and EF Core stores, and the in-memory, Azure Storage Queues and Azure Service Bus transports are built and tested. Azure services were tested against Azurite and the Service Bus emulator, not a real subscription. The public API is recorded in the `PublicAPI.Shipped.txt` files and is frozen for the 1.0 line from this release candidate; only fixes found during the candidate period can still change it. Not built: Kafka, RabbitMQ, AWS and Google Cloud adapters, Cosmos DB and DynamoDB stores, an Aspire package, `Sinew.AI`. [What is built](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md) lists everything, including the limits.

## Build from source

```powershell
dotnet build -c Release
dotnet test --solution Sinew.slnx -c Release
```

The PostgreSQL integration tests need Docker. To run the docs locally: `npm --prefix docs ci; npm --prefix docs run dev`.

## Contributing, security and licence

See [CONTRIBUTING.md](https://github.com/thomas-tran/sinew/blob/develop/CONTRIBUTING.md) and [SECURITY.md](https://github.com/thomas-tran/sinew/blob/develop/SECURITY.md). Sinew is licensed under [Apache-2.0](https://github.com/thomas-tran/sinew/blob/develop/LICENSE), with no commercial or source-available dependencies. Runtime and shipped dependencies are MIT, Apache-2.0, BSD or MPL-2.0 (or Microsoft first-party under MIT-equivalent terms). Test-only tooling from Microsoft under its own licence is allowed and listed with a justification in [dependency-licences.md](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/dependency-licences.md).
