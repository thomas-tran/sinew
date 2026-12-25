---
title: Architecture decision records
description: The list of decision records that explain why Sinew behaves as it does, grouped by area.
type: design
area: design
verified: 20cad23
---

# Architecture decision records

::: info Status
These are design records, not usage pages. Each one says what was decided, why, the options rejected and the consequences, as of the date on the record. Where a record and the code disagree, the code decides. For how to use a feature, read the [guide](/guide/); for how it works inside, read the [technical design](/design/).
:::

## Messaging core

| Record | Decision |
|---|---|
| [M1](/adr/M1-dispatcher-to-outbox) | `PublishAsync` stages integration events in a scope-bound store transaction |
| [M2](/adr/M2-outbox-ordering) | The outbox sequence is assigned at commit, not at insert |
| [M3](/adr/M3-consumer-host) | The consumer host |
| [M5](/adr/M5-scheduling-and-idempotency) | Scheduling and idempotency share the outbox transaction path |
| [M8](/adr/M8-string-identity-and-wire-profiles) | String identity and wire profiles |
| [M10](/adr/M10-consumer-lifecycle-and-failure-policies) | Consumer lifecycle, failure policies and quarantine |
| [M11](/adr/M11-direct-publish-and-messaging-telemetry) | Direct publish, messaging telemetry and Entra app-only callers |
| [M13](/adr/M13-batch-processing-and-ordered-consumption) | Batch processing and ordered consumption |
| [M14](/adr/M14-retention-and-receiver-supervision) | Retention, observability gauges and receiver supervision |

## Stores, transports and security

| Record | Decision |
|---|---|
| [M4](/adr/M4-efcore-store) | The EF Core store joins the application's `SaveChanges` and orders the outbox at commit |
| [M15](/adr/M15-sql-assets) | Where the SQL lives |
| [M16](/adr/M16-quarantine-operator-endpoints-and-cli) | Quarantine operator endpoints and the `sinew quarantine` commands |
| [M18](/adr/M18-outbox-quarantine) | Outbox quarantine (proposed) |
| [M7](/adr/M7-azure-storage-queues) | Azure Storage Queues transport |
| [M12](/adr/M12-azure-service-bus-and-functions) | Azure Service Bus transport, existing-topology mode and the Azure Functions trigger adapter |
| [M17](/adr/M17-rabbitmq-transport) | RabbitMQ transport |
| [M19](/adr/M19-claim-check) | Claim check for large payloads (not reviewed) |
| [M20](/adr/M20-azure-event-hubs-transport) | Azure Event Hubs transport (not reviewed) |
| [M21](/adr/M21-cosmos-db-store) | Azure Cosmos DB store (not reviewed) |
| [M22](/adr/M22-azure-hosting-packages) | Azure Monitor and Container Apps packages (not reviewed) |
| [M6](/adr/M6-message-encryption) | Message-body encryption |
| [M9](/adr/M9-azure-key-vault-key-provider) | Azure Key Vault key provider |

## Dispatch and the public API

| Record | Decision |
|---|---|
| [S1](/adr/S1-route-lookup-and-interceptors) | Route lookup by runtime type, no interceptors |
| [S2](/adr/S2-struct-next-pipeline) | Struct `Next` continues the behavior chain without allocating |
| [S4](/adr/S4-generator-on-the-dotnet-10-sdk) | The generator builds against Roslyn 5.0 and runs in the .NET 10 SDK |
| [P1](/adr/P1-public-api-shape-rules-for-1-0) | Public API shape rules for 1.0 |

## Tooling

| Record | Decision |
|---|---|
| [T1](/adr/T1-topology-and-environment-check) | The service writes its messaging topology to a file, `sinew topology` reads it, and `sinew environment check` states only what can be read (proposed, not reviewed) |

## Not built

| Record | Decision |
|---|---|
| [A1](/adr/A1-durable-agents-and-the-agent-framework) | Integrate with Microsoft Agent Framework durable agents; do not rebuild them. The integration (`Sinew.AI`) is not built. |

## Related

- [Technical design](/design/)
- [Learning path](/introduction/learning-path)
