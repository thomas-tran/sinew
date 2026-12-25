---
title: Azure
description: Which Azure services Sinew supports today, how they fit together, and what was never run in Azure.
type: concept
area: transports
verified: develop e9aa58c
---

# Azure

::: info Status
Built. Tested on .NET 10 and .NET 11: the packages in the table below. Verified against: emulators and containers (Service Bus, Azurite, Event Hubs, Cosmos DB) and local stand-ins (Key Vault, Functions, Azure Monitor). Not verified: **any real Azure service**, Entra ID sign-in, a Functions host, Container Apps, throughput and cost. Not built: Bicep or Terraform export, Durable Task, Event Grid. Azure SQL is not verified: the [EF Core store](/guide/stores/entity-framework-core) was tested on SQL Server 2022 on LocalDB and PostgreSQL only. Decision records: [M7](/adr/M7-azure-storage-queues), [M9](/adr/M9-azure-key-vault-key-provider), [M12](/adr/M12-azure-service-bus-and-functions), [M19](/adr/M19-claim-check), [M20](/adr/M20-azure-event-hubs-transport), [M21](/adr/M21-cosmos-db-store), [M22](/adr/M22-azure-hosting-packages).
:::

This page says which Azure services Sinew works with, how the pieces connect, and where the edges are.

## Definition

Sinew supports Azure through nine packages, one per service. The core never depends on an Azure SDK.

## Context

The service keeps its business data and its outbox and inbox in its own database through a store package (`Sinew.Store.PostgreSql`, `Sinew.Store.EntityFrameworkCore` on SQL Server or PostgreSQL, or `Sinew.Store.CosmosDb`). A transport package carries messages between services. The other Azure packages supply the keys for message encryption, the place for large payloads, and the hosting.

## Concepts

| Need | Azure service | Package | Notes |
|---|---|---|---|
| Commands, events with topics, ordered by key, dead-letter | Service Bus | `Sinew.Transport.AzureServiceBus` | Entra ID sign-in, existing-topology mode by default |
| Cheap queue, no topics or order | Storage Queues | `Sinew.Transport.AzureStorageQueues` | 48 KiB messages, reject deletes |
| A stream that many readers follow at their own pace | Event Hubs | `Sinew.Transport.AzureEventHubs` | An offset per partition, no per-message settlement: read [its limits](/guide/transports/azure-event-hubs) first |
| Consumer runs as a Function | Functions (isolated worker) | `Sinew.Transport.AzureFunctions` | Service Bus trigger only; auto-complete off |
| Message-body key protection | Key Vault | `Sinew.Messaging.KeyVault` | Wraps a local data key; `DefaultAzureCredential` only |
| Business data and outbox | Azure Database for PostgreSQL or Azure SQL (neither verified) | `Sinew.Store.PostgreSql`, `Sinew.Store.EntityFrameworkCore` | Verified only against PostgreSQL 17.6 in a container and SQL Server 2022 on LocalDB |
| Business data and outbox in documents | Cosmos DB for NoSQL | `Sinew.Store.CosmosDb` | A transaction covers one logical partition: read [its limits](/guide/stores/cosmos-db) first |
| Payloads above the limit of the broker | Blob Storage | `Sinew.ClaimCheck.AzureBlob` | You delete old blobs with a lifecycle rule |
| Hosting | Container Apps | `Sinew.Hosting.AzureContainerApps` | Shutdown, relay names, probes |
| Traces, metrics and logs | Application Insights | `Sinew.Hosting.AzureMonitor` | Microsoft's OpenTelemetry exporter |

## How it works

A typical Azure service: Orders writes an order and an `AuthorizePayment` command in one PostgreSQL transaction. The relay sends the command to a Service Bus queue. The Payments service consumes it, either through its own receiver or through a Functions trigger, writes its inbox record and results in one transaction, and settles the message. Rejected messages are dead-lettered with their reason and description. The Service Bus guide has the complete flow and the lock and retry behaviour.

No Azure-specific diagram is written. The [Aspire shop sequence](/diagrams/09b-aspire-shop-order-sequence.html) shows the same flow on Storage Queues.

## Using it

- Service Bus: register with `UseAzureServiceBus("<namespace>.servicebus.windows.net", credential, configure)`. See [Azure Service Bus](/guide/transports/azure-service-bus).
- Storage Queues: `UseAzureStorageQueues(connectionString)` or a client factory for managed identity. See [Azure Storage Queues](/guide/transports/azure-storage-queues).
- Functions: `RunReceivers = false`, `AddSinewServiceBusTrigger()`, auto-complete off. See [Azure Functions trigger](/guide/transports/azure-functions).
- Key Vault: `UseKeyVaultKeyProvider(keyUri, wrappedKeysConfiguration, configure)`. See [Key Vault key provider](/guide/security/key-vault).
- Event Hubs: `UseAzureEventHubs(...)`. See [Azure Event Hubs](/guide/transports/azure-event-hubs).
- Cosmos DB: `UseCosmosDb(...)`. See [Cosmos DB store](/guide/stores/cosmos-db).
- Blob Storage: `UseAzureBlobClaimCheck(containerUri)`. See [claim check](/guide/durability/claim-check).
- Container Apps: `UseAzureContainerApps()` and `MapSinewProbes()`. See [Azure Container Apps](/guide/cloud/azure-container-apps).
- Application Insights: `AddSinewAzureMonitor()`. See [Azure Monitor](/guide/cloud/azure-monitor).
- Local development: the Aspire shop sample runs on Azurite. For the Service Bus emulator, `UseAzureServiceBusEmulator` registers the transport; the emulator needs you to accept its licence terms. See the Service Bus guide.

## Configuration

Each package has its own options; the pages above list them. Key Vault options (`KeyVaultKeyProviderOptions`): `CacheLifetime` 15 minutes (maximum 24 hours), `CacheCapacity` 64 (1 to 4096), `UnwrapTimeout` 30 seconds, `ManagedIdentityClientId` none, `VerifyOnStartup` true.

## Behaviour under failure

| Failure | What the framework does | What you do |
|---|---|---|
| Service Bus entity missing in the default mode | The host refuses to start and names the entity | Create it, or use `CreateMissing` in development |
| Identity lacks the management right | The topology check fails and says so | Grant Data Owner for the check, or use `ExistingUnchecked` |
| Key Vault unreachable at start | Start fails when `VerifyOnStartup` is true | Fix access, or set it false knowingly |
| Storage Queues message above 48 KiB | The send fails; the outbox row blocks its shard | Shrink the payload, or register a [claim check](/guide/durability/claim-check) store |
| Trigger with auto-complete on | The host completes the message again and fails | Turn auto-complete off |

## Security considerations

Service Bus and Key Vault use Entra ID through `DefaultAzureCredential`; the managed identity is the intended identity in Azure. Roles needed: Service Bus Data Sender and Data Receiver on entities, Data Owner for the management check, Key Vault `unwrapKey` on the key (and `wrapKey` where you create wrapped keys). Storage Queues takes a connection string with a key, or a factory with a credential; Entra ID was not exercised. The guide of each other package names its roles. Scope roles to entities, not the namespace.

## Limits and non-goals

- No real Azure service has been used in verification. The Service Bus emulator and Azurite differ from the services in places, listed in the guides.
- No Bicep or Terraform export.
- Cost and throughput are not measured.

## Operations

Metrics from Azure packages: `sinew.consumer.lease.lost` (Service Bus, Storage Queues, Functions), `sinew.keyvault.calls` (tags `sinew.keyvault.operation`, `sinew.keyvault.outcome`) and `sinew.keyvault.cache.hits`. Storage Queues feeds `sinew.consumer.backlog`. See [Observability](/guide/observability).

## Compare and choose

Choose Service Bus when you need topics, per-key order, native duplicate detection or dead-lettering. Choose Storage Queues when cost and simplicity matter and the limits are acceptable. Choose the Functions adapter only when Functions must own the consumer; it cannot delay retries.

## Related

- [Transports overview](/guide/transports/)
- [Azure Service Bus](/guide/transports/azure-service-bus)
- [Azure Storage Queues](/guide/transports/azure-storage-queues)
- [Azure Functions trigger](/guide/transports/azure-functions)
- [Key Vault key provider](/guide/security/key-vault)
- [Hosting](/guide/hosting)
