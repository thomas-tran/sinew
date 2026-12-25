---
title: "Architecture overview"
description: The parts of Sinew, how they depend on each other, which packages are built, and where the guarantees come from.
type: concept
area: architecture
verified: 5457b84
---

# Architecture overview

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: in-process fakes, PostgreSQL 17.6, SQL Server 2022, Azurite and the emulators of Service Bus, Event Hubs and Cosmos DB. Not verified: any real Azure service, production load. Not built: Kafka, AWS and Google Cloud adapters, a DynamoDB store, an Aspire package, `Sinew.AI`. Decisions are recorded in the [ADRs](/adr/M1-dispatcher-to-outbox). The earlier design document is kept in the repository as history only.
:::

Sinew is a set of 23 NuGet packages. A service references the core and adds the messaging, store and transport packages it needs. The source generator and analyzers are not packages of their own; they ship inside `Sinew`.

## Definition

The **core** dispatches messages in process. The **messaging core** adds a transactional outbox, a relay, a consumer host and an inbox. **Stores** persist messaging state; **transports** move messages between processes. See the [glossary](/reference/glossary).

## Context

Without a shared structure, in-process calls and broker messages get different access rules and failure handling, and writing to a database and publishing to a broker in two steps can lose messages.

## Concepts

### Packages

| Package | Role | Depends on |
|---|---|---|
| `Sinew.Abstractions` | Message and handler interfaces, caller types, attributes | none |
| `Sinew` | Dispatcher, pipeline, access guard, generator, analyzers | Abstractions |
| `Sinew.Validation` | Adapter over `Microsoft.Extensions.Validation` | Sinew |
| `Sinew.AspNetCore` | `MapCommand`, `MapQuery`, callers from claims (`UseSinewCaller` for other endpoints), idempotent POST | Sinew, Messaging |
| `Sinew.Compat.MediatR` | MediatR-shaped API over the dispatcher | Sinew |
| `Sinew.Messaging` | Outbox, relay, consumer host, inbox, sagas, scheduling, idempotency, encryption, quarantine, in-memory store | Sinew, Abstractions |
| `Sinew.Interop` | Plain-property wire profile for partner systems | Messaging |
| `Sinew.Store.PostgreSql`, `Sinew.Store.EntityFrameworkCore`, `Sinew.Store.CosmosDb` | Message stores | Messaging |
| `Sinew.Transport.InMemory`, `.AzureStorageQueues`, `.AzureServiceBus`, `.AzureEventHubs`, `.RabbitMq` | Transports | Messaging |
| `Sinew.Transport.AzureFunctions` | Adapter for a Service Bus trigger in an isolated-worker function | Messaging, `Sinew.Transport.AzureServiceBus` |
| `Sinew.Messaging.KeyVault` | Key Vault key provider | Messaging |
| `Sinew.ClaimCheck.AzureBlob` | Large payloads in Azure Blob Storage | Messaging |
| `Sinew.Hosting.AzureContainerApps` | Shutdown, relay name and probes in Azure Container Apps | Messaging, ASP.NET Core |
| `Sinew.Hosting.AzureMonitor` | Export of traces, metrics and logs to Application Insights | Sinew |
| `Sinew.Testing` | `TestHost`, `FakeDispatcher`, `TestCaller` | Sinew |
| `Sinew.Testing.Conformance` | Store and transport conformance kits | Messaging |
| `Sinew.Tool` | `sinew` CLI: route manifest, manifest check, explain, topology, environment check, quarantine commands | Sinew, Sinew.Messaging |

Transports and stores are separate packages, so the core never depends on a cloud SDK. Every store and transport must pass the conformance kit.

### Trust boundaries

A route is internal unless `[Access]` opens it. Entry adapters (ASP.NET Core, the consumer host, your own code) establish the caller; the dispatcher checks it. The database and the broker are outside the process and trusted only through their own credentials.

## How it works

The sequence below is the Aspire shop sample's order flow.

![Sequence of placing an order in the Aspire shop sample, from the HTTP request through the outbox and relay to the consumer.](/diagrams/09b-aspire-shop-order-sequence.svg)

<DiagramInteractive name="09b-aspire-shop-order-sequence" />

### Reading the diagram

Read top to bottom; each arrow is one step in time. Solid arrows are calls, labelled arrows between services are messages. The step that matters: the order and the outbox row commit in one database transaction, and everything after the commit is retried until it succeeds.

1. The client sends the request; the access guard and validation run.
2. The handler writes the order and stages the event in one transaction (atomic).
3. The relay claims committed rows and sends them (at least once).
4. The consumer checks the inbox and runs the handler in one transaction (effects once).
5. A failed send or handler is retried; a rejected message can be quarantined.

| Step | Who | Committed here | Can fail here |
|---|---|---|---|
| 2 | Order service | Order and outbox row | Rollback: nothing is staged |
| 3 | Relay | Row marked sent | Crash after send: sent again, same ID |
| 4 | Consumer | Inbox record and handler writes | Handler exception: retry, then reject |

The failure paths are drawn in the [failure-path diagram](/diagrams/09c-aspire-shop-failure-paths.html) and tabulated in [failure behaviour](/guide/operations/failure-behaviour). The container layout is in the [containers diagram](/diagrams/09a-aspire-shop-containers.html).

## Using it

Start with [getting started](/introduction/getting-started), then [publishing integration events](/guide/messaging/publishing-integration-events) and the [Aspire shop sample](/guide/samples/aspire-shop).

## Configuration

See the [configuration reference](/reference/configuration) and [packages](/reference/packages).

## Behaviour under failure

See [failure behaviour](/guide/operations/failure-behaviour).

## Security considerations

See [security design](/design/security) and the [threat model](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/threat-model.md). One outside security review was done in December 2026; it was not a dedicated cryptography review.

## Limits and non-goals

Delivery is at least once, never exactly once. Not built: the adapters listed in the status banner. Ordering across processes depends on the transport.

## Operations

See [observability](/guide/observability) and the [metrics reference](/reference/metrics).

## Compare and choose

See [choosing Sinew](/introduction/choosing).

## Related

- [Design overview](/design/)
- [What is Sinew?](/introduction/what-is-sinew)
