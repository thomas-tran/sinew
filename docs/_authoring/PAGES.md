# Page list (the only valid link targets)

Paths are relative to `docs/`. Link as `/path/without-extension` (index pages as the folder path with a trailing slash).

## Introduction (writer A)
- introduction/what-is-sinew.md
- introduction/getting-started.md
- introduction/concepts.md
- introduction/choosing.md            (when to use, comparison, parity summary)
- introduction/mediatr-alternative.md  (the options after MediatR 13, compared)
- introduction/mediatr-vs-sinew.md     (side-by-side code and behaviour)
- introduction/from-mediatr.md
- introduction/from-wolverine.md      (also MassTransit and NServiceBus)
- introduction/target-frameworks.md   (.NET 10 and .NET 11)

## Guide: messages and handlers (writer B)
- guide/configuration.md
- guide/messages.md                   (message types, names, versions, serialization, contracts package, schema compatibility)
- guide/handlers/index.md             (handler interfaces, discovery, DI, cancellation, pure handlers, IMessageContext)
- guide/handlers/events.md            (local events, publish strategies, handler isolation)
- guide/handlers/streaming.md
- guide/handlers/middleware.md        (behaviors, hooks, exception handlers/actions, application rules, ordering)
- guide/handlers/validation.md
- guide/handlers/error-handling.md    (error actions, timeouts, circuit breakers, poison policy)
- guide/handlers/batching.md

## Guide: messaging (writer C)
- guide/messaging/index.md            (delivery modes, IDispatcher overview)
- guide/messaging/sending-and-publishing.md
- guide/messaging/routing.md
- guide/messaging/topics-and-broadcast.md
- guide/messaging/batch-processing.md   (built: batch subscriptions)
- guide/messaging/ordered-processing.md (built: ordered subscriptions and relay order)
- guide/messaging/partitioning.md     (partitioned sequential processing)
- guide/messaging/scheduling.md       (scheduled, cancel, recurring, expiry)
- guide/messaging/local-queues.md
- guide/messaging/request-reply.md
- guide/messaging/headers-and-metadata.md
- guide/sagas.md
- guide/workflows.md                  (Temporal, Durable Task, Dapr Workflow integration)

## Guide: durability, stores, tenancy (writer D)
- guide/durability/index.md           (unit of work, outbox, relay modes, inbox)
- guide/durability/idempotency.md     (end-to-end, 7 layers)
- guide/durability/quarantine.md      (dead letters: browse, replay, discard)
- guide/durability/claim-check.md
- guide/stores/index.md               (store matrix, choosing)
- guide/stores/postgresql.md
- guide/stores/sql-server.md
- guide/stores/entity-framework-core.md
- guide/stores/cosmos-db.md
- guide/stores/dynamodb.md
- guide/stores/other-stores.md        (MongoDB, SQLite, MySQL note)
- guide/multi-tenancy.md

## Guide: transports and cloud (writer E)
- guide/transports/index.md           (capability model, choosing, conformance)
- guide/transports/azure-service-bus.md
- guide/transports/azure-event-hubs.md
- guide/transports/rabbitmq.md
- guide/transports/kafka.md           (consumer groups and share groups; MSK, Confluent, Event Hubs Kafka, Google Managed Kafka)
- guide/transports/amazon-sqs-sns.md
- guide/transports/google-pubsub.md
- guide/transports/mqtt.md
- guide/transports/dapr.md
- guide/transports/database-queues.md
- guide/transports/in-memory.md       (in-memory and durable-local)
- guide/cloud/azure.md
- guide/cloud/aws.md
- guide/cloud/google-cloud.md

## Guide: platform, security, operations (writer F)
- guide/http.md                       (MapCommand, MapQuery, MapStream, ProblemDetails, OpenAPI, idempotency keys)
- guide/security/access.md            (access policy, caller identity, resource authorization)
- guide/security/manifest.md          (manifest, CI diff gate)
- guide/security/encryption.md        (payload encryption, data classification, redaction)
- guide/ai.md                         (MCP tools, agents, streaming, M.E.AI behaviors)
- guide/hyperscale/scale-tiers.md
- guide/hyperscale/admission.md       (overload, shedding, rate limits, fairness)
- guide/hyperscale/cdc-relay.md
- guide/hyperscale/cells-and-regions.md
- guide/testing.md
- guide/observability.md
- guide/diagnostics.md                (CLI, explain, analyzers overview)
- guide/hosting.md                    (Aspire, serverless, modular monolith)
- reference/analyzers.md
- reference/configuration.md
- reference/metrics.md
- reference/packages.md

## Technical design (writers G and H)
Writer G:
- design/index.md                     (overview, goals, NFRs, component map, reading order)
- design/source-generator.md
- design/dispatcher-and-pipeline.md
- design/caller-identity-and-access.md
- design/envelope-and-codecs.md
- design/message-store-schema.md      (DDL for PostgreSQL and SQL Server; Cosmos DB documents; DynamoDB items)
- design/manifest.md
- design/versioning-and-compatibility.md
Writer H:
- design/relay.md                     (signal + sweeper, CDC, lease and fencing)
- design/consumer-host.md             (receive loop, settlement, dedupe, keyed scheduler, parking, rebalance)
- design/transport-spi.md             (interfaces, capabilities, conformance kit)
- design/sagas.md
- design/admission-control.md
- design/multi-tenancy.md
- design/scheduling.md                (scheduled and recurring messages, leases)
- design/security.md                  (threat model)
- design/testing-strategy.md          (conformance kit, deterministic simulation, scale suite)
