---
title: Key capabilities
description: What Sinew does today, marked built or not built, with the page that explains each capability.
type: concept
area: introduction
verified: 5457b84
---

# Key capabilities

::: info Status
Built. Tested on .NET 10 and .NET 11 for every row marked Built. Verified against: in-process fakes, PostgreSQL 17.6 and SQL Server 2022 in containers, a RabbitMQ container, Azurite and the Service Bus emulator. Not verified: any real Azure service, any production use. The latest stable version is 1.0.0; 1.1.0-rc.2 is a release candidate of the next minor version. The list of record is [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md); where it differs from the code, the code decides.
:::

This page lists what Sinew can do, so you can decide whether to read on. It marks each capability Built or Not built. A capability that is not built is not documented as a feature anywhere on this site.

## Definition

A capability is something you can use today with the packages in this repository. "Built" means the code exists and tests cover it. It does not mean production-proven.

## Capabilities

### Dispatch (layer 1)

| Capability | Status | Read |
|---|---|---|
| Commands, queries, events and stream queries, routed by a source generator | Built | [Handlers](/guide/handlers/) |
| Behaviors, before, after and finally hooks | Built | [Middleware](/guide/handlers/middleware) |
| Validation with `IValidator<T>`, and DataAnnotations through the `Sinew.Validation` package | Built | [Validation](/guide/handlers/validation) |
| Handler lifetimes and generic handlers | Built | [Handlers](/guide/handlers/) |
| MediatR compatibility package | Built | [From MediatR](/introduction/from-mediatr) |
| ASP.NET Core endpoints and idempotent POST | Built | [HTTP endpoints](/guide/http) |
| Testing kit: test host, fake dispatcher, test callers, message log | Built | [Testing](/guide/testing) |

### Policy (layer 2)

| Capability | Status | Read |
|---|---|---|
| Access rule on every route, with caller kinds | Built | [Access](/guide/security/access) |
| Route manifest and a CI check | Built | [Manifest](/guide/security/manifest) |
| Message-body encryption (AES-256-GCM) with `[Encrypted]`, a warning for unencrypted `[PersonalData]`, Key Vault key provider | Built | [Encryption](/guide/security/encryption) |
| Rate limiting | Not built | |

### Messaging (layer 3)

| Capability | Status | Read |
|---|---|---|
| Outbox, relay with leases and fencing, consumer host, inbox | Built | [Durability](/guide/durability/) |
| Quarantine and replay, with operator endpoints and the `sinew quarantine` commands | Built | [Quarantine](/guide/durability/quarantine) |
| Sagas with timeouts, scheduling, recurring messages | Built | [Sagas](/guide/sagas) |
| Batch and ordered consumption, retention | Built | [Messaging](/guide/messaging/) |
| Idempotency receipts | Built | [Idempotency receipts](/guide/durability/idempotency-receipts) |
| Plain-properties wire profile for partner systems (`Sinew.Interop`) | Built | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
| Stores: in-memory, PostgreSQL, EF Core (SQL Server and PostgreSQL) | Built | [Stores](/guide/stores/) |
| Transports: in-memory, Azure Service Bus, Azure Storage Queues, RabbitMQ, Azure Functions trigger adapter | Built | [Transports](/guide/transports/) |
| Kafka, AWS and Google Cloud adapters | Not built | [Transports](/guide/transports/) |
| Azure Event Hubs transport, Cosmos DB store | Built, tested on the emulators | [Event Hubs](/guide/transports/azure-event-hubs), [Cosmos DB](/guide/stores/cosmos-db) |
| Azure Container Apps and Azure Monitor packages | Built, never run in Azure | [Container Apps](/guide/cloud/azure-container-apps), [Azure Monitor](/guide/cloud/azure-monitor) |
| DynamoDB store | Not built | [Stores](/guide/stores/) |
| Claim check (large payloads through Azure Blob Storage) | Built | [Claim check](/guide/durability/claim-check) |
| Request/reply, `PublishToTopicAsync` | Not built | |
| Aspire package, `Sinew.AI` | Not built | |

## How it compares

The comparison with other .NET libraries is in [choosing Sinew](/introduction/choosing) and in the migration pages for [MediatR](/introduction/from-mediatr), [Mediator.Net](/introduction/from-mediator-net), [MassTransit](/introduction/from-masstransit) and [Wolverine, MassTransit and NServiceBus](/introduction/from-wolverine).

## Limits and non-goals

- Delivery is at least once, never exactly once.
- Sinew is not a stream processor, event store or long-running workflow engine.
- One outside security review was done in December 2026; it was not a dedicated cryptography review.

## Related

- [What is Sinew?](/introduction/what-is-sinew)
- [Getting started](/introduction/getting-started)
- [Learning path](/introduction/learning-path)
