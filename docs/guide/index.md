---
title: How-to guides
description: The task-oriented guides, grouped by what you want to do, with the order to read them in.
type: guide
area: introduction
verified: 5457b84
---

# How-to guides

::: info Status
Each guide carries its own status banner. Guides about features that are not built say so at the top, and the sidebar marks them "(not built)". This page only groups them.
:::

A guide answers "how do I do X". If you do not yet know the idea behind X, read the [concept](/concepts/) first. If you want to learn by building, use the [tutorials](/tutorials/).

## Set up

- [Configuration](/guide/configuration)
- [Messages](/guide/messages)
- [Hosting](/guide/hosting) (Aspire, serverless, modular monolith)
- [Testing](/guide/testing)

## Handle messages in a process

- [Handlers](/guide/handlers/), [local events](/guide/handlers/events), [streaming](/guide/handlers/streaming)
- [Middleware](/guide/handlers/middleware), [validation](/guide/handlers/validation), [error handling](/guide/handlers/error-handling), [batching](/guide/handlers/batching)
- [HTTP endpoints](/guide/http)

## Send messages between services

- [Messaging](/guide/messaging/) and [durable messaging](/guide/durability/): [outbox and relay](/guide/messaging/outbox-and-relay), [consumer and inbox](/guide/messaging/consumer-and-inbox), [routing](/guide/messaging/routing)
- [Publishing integration events](/guide/messaging/publishing-integration-events)
- [Consumer host](/guide/messaging/consumer-host), [consumer lifecycle](/guide/messaging/consumer-lifecycle)
- [Batch processing](/guide/messaging/batch-processing), [ordered processing](/guide/messaging/ordered-processing), [scheduling](/guide/messaging/scheduling)
- [Direct publish](/guide/messaging/direct-publish), [retention](/guide/messaging/retention)
- [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop), [interop acceptance suite](/guide/messaging/interop-acceptance)
- [Sagas](/guide/sagas), [idempotency receipts](/guide/durability/idempotency-receipts), [quarantine](/guide/durability/quarantine)

## Choose and connect infrastructure

- [Stores](/guide/stores/): [PostgreSQL](/guide/stores/postgresql-message-store), [Entity Framework Core](/guide/stores/entity-framework-core), [SQL Server](/guide/stores/sql-server)
- [Transports](/guide/transports/): [Azure Service Bus](/guide/transports/azure-service-bus), [Azure Storage Queues](/guide/transports/azure-storage-queues), [RabbitMQ](/guide/transports/rabbitmq), [Azure Functions](/guide/transports/azure-functions), [in-memory](/guide/transports/in-memory)
- [Azure](/guide/cloud/azure)
- [Aspire shop sample](/guide/samples/aspire-shop)

## Secure it

- [Access and caller identity](/guide/security/access), [manifest and CI gate](/guide/security/manifest)
- [Message-body encryption](/guide/security/encryption), [Key Vault key provider](/guide/security/key-vault), [Entra app-only callers](/guide/security/entra-app-only)
- [Multi-tenancy](/guide/multi-tenancy)

## Observe and diagnose

- [Observability](/guide/observability), [diagnostics and the CLI](/guide/diagnostics)
- [Failure behaviour](/guide/operations/failure-behaviour), [blocked outbox runbook](/guide/operations/outbox-runbook)
- [Versions, support and changes](/guide/support)

## Work with AI tools

- [Using AI coding assistants](/guide/ai-assistants)
- [AI agents and MCP](/guide/ai) (not built)

## Next steps

- Run it in production: [Operations](/operations/).
- Look something up: [Reference](/reference/).
