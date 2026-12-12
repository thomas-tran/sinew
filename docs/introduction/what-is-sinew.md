---
title: "What is Sinew?"
description: What Sinew is, the problem it addresses, its three layers, what is built today and what it is not.
type: concept
area: introduction
verified: 5457b84
---

# What is Sinew?

::: info Status
Built. Tested on .NET 10 and .NET 11: local dispatch, access policy, the source generator, the testing kit, the ASP.NET Core adapter, MediatR compatibility, and the messaging core (outbox, relay, consumer host, inbox, sagas, scheduling, idempotency, encryption) with in-memory and PostgreSQL stores, an EF Core store (SQL Server and PostgreSQL), and in-memory, Azure Service Bus, Azure Storage Queues and RabbitMQ transports with an Azure Functions trigger adapter. Verified against: in-process fakes, PostgreSQL 17.6 and SQL Server 2022 in containers, a RabbitMQ container, Azurite, and the Service Bus emulator. Not verified: any real Azure service, any production use. The latest published version is 1.0.0-rc.2, a pre-release on NuGet; 1.0.0 is not released. Not built: Kafka, AWS and Google Cloud adapters, Cosmos DB and DynamoDB stores, an Aspire package, `Sinew.AI`. The full list is in [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md).
:::

Sinew is a .NET 10 or later library for sending commands, queries and events inside one process, and for sending integration events between services through a transactional outbox. It keeps the MediatR programming model (`SendAsync`, `PublishAsync`, handlers, behaviors), wires handlers at build time with a source generator, and adds access control on every route.

## Definition

Sinew is a typed dispatcher plus an optional messaging core. The dispatcher routes a message to one handler (or to every handler, for an event) through a fixed pipeline. The messaging core stores outgoing messages in the same database transaction as your data and delivers them to a broker at least once. See the [glossary](/reference/glossary) for the terms used below.

## Context

Many .NET services use one library for in-process commands and queries and another, or hand-written code, for broker messages. The costs are real:

| Problem | What it means in practice |
|---|---|
| Two stacks | In-process dispatch and messaging have separate pipelines, error handling and telemetry |
| No access control | Any code that can resolve a sender can call any handler, and nothing records which commands are reachable from HTTP or a broker |
| Reflection and scanning | Assembly scanning does not suit Native AOT or trimming |
| Lost messages | Writing to a database and publishing to a broker in two steps loses or duplicates messages when a process fails between them |

## Who it is for

Sinew is for .NET teams that build several services, know ASP.NET Core and EF Core, and want one pipeline for in-process commands and for messages between services. It suits a team that is replacing MediatR, needs to review who can call what, or needs events that survive a crash over PostgreSQL, SQL Server or Azure messaging. It does not suit a team that needs a vendor-supported product or an adapter that is not built today. [Choosing Sinew](/introduction/choosing) lists both cases.

## Concepts

### Three layers

1. **Core** (`Sinew`, `Sinew.Abstractions`). Source-generated in-process dispatch with `ICommand`, `IQuery`, `IStreamQuery` and `IEvent`, a pipeline of behaviors and hooks, and an admission stage.
2. **Policy.** A route without `[Access]` is internal. The dispatcher checks the caller kind at run time, and `Sinew.Tool` prints and checks a route manifest. See [access](/guide/security/access) and [manifest](/guide/security/manifest).
3. **Messaging** (`Sinew.Messaging` and adapters). Outbox, relay, consumer host, inbox, sagas, scheduling and idempotency receipts. Stores and transports are separate packages chosen in configuration.

A service can use layer 1 alone. Layers 2 and 3 are opt-in.

### Delivery guarantee

Delivery is at least once. A message that is redelivered is handled once for work done in the handler's own store transaction (the inbox records it). It is never at most once. See [consumer and inbox](/guide/messaging/consumer-and-inbox).

## How it works

1. You write a message record and a handler.
2. At build time the generator finds the handler and emits a route; you call `AddSinew()` once and the generated `Add<Name>Module()` for each project.
3. At run time `IDispatcher` runs the pipeline and calls the handler.
4. For an integration event, `PublishAsync` stages a row in the outbox in the caller's store transaction; the relay sends it after commit; a subscription's consumer handles it with an inbox check.

The [component architecture](/architecture) page shows the parts and what is built.

## Using it

A query and its handler, from the compiled getting-started sample:

<<< @/../samples/DocSamples/GettingStarted.cs#query{csharp}

Registration and a call:

<<< @/../samples/DocSamples/GettingStarted.cs#wiring{csharp}

The [getting started walk-through](/introduction/getting-started) builds this end to end. Integration events are in [publishing integration events](/guide/messaging/publishing-integration-events).

## Configuration

Dispatcher options are on `SinewOptions`; messaging is configured with `AddSinewMessaging`. See the [configuration reference](/reference/configuration).

## Behaviour under failure

| Failure | What Sinew does | Guarantee | What you do |
|---|---|---|---|
| Process stops after commit, before send | The relay finds the row and sends it | At least once | Nothing |
| Process stops after send, before the relay marks the row | The row is sent again with the same message ID | At least once; the inbox drops the duplicate | Keep handlers' effects in the inbox transaction |
| Handler throws | The consumer applies the failure policy; a rejected message can be quarantined | Not lost | See [failure behaviour](/guide/operations/failure-behaviour) |

## Security considerations

A route is reachable only by the caller kinds listed in `[Access]`; the default is internal. Message bodies can be encrypted with AES-256-GCM ([encryption](/guide/security/encryption)). Sinew does not hold keys and does not certify compliance. One outside security review was done in December 2026; it was not a dedicated cryptography review. See the [threat model](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/threat-model.md).

## Limits and non-goals

- Not a stream processor, event store, actor runtime or long-running workflow engine. Sagas cover short compensating flows.
- Not exactly-once delivery.
- Not a sidecar: it runs in your process.
- Performance figures are in the [benchmarks](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md#performance) section of stage status, with the machine named; this page makes no claim.

## Operations

Dispatch emits the `sinew.dispatch.duration` histogram and spans; messaging adds relay, consumer, retention and quarantine metrics. See the [metrics reference](/reference/metrics) and [observability](/guide/observability).

## Compare and choose

See [choosing Sinew](/introduction/choosing) and the migration pages for [MediatR](/introduction/from-mediatr), [Mediator.Net](/introduction/from-mediator-net), [MassTransit](/introduction/from-masstransit) and [Wolverine, MassTransit and NServiceBus](/introduction/from-wolverine).

## Related

- Next: [Key capabilities](/introduction/capabilities), then the [learning path](/introduction/learning-path)
- [Getting started](/introduction/getting-started)
- [Concepts](/concepts/) and the [vocabulary overview](/introduction/concepts)
- [Architecture](/architecture)
- [Supported .NET versions](/introduction/target-frameworks)
