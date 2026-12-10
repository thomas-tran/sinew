---
title: Azure
description: Which Azure services Sinew supports today (Service Bus, Storage Queues, Key Vault, Functions), how they fit together, and what is not built.
type: concept
area: transports
verified: 5457b84
---

# Azure

::: info Status
Built. Tested on .NET 10 and .NET 11: the [Service Bus transport](/guide/transports/azure-service-bus), the [Storage Queues transport](/guide/transports/azure-storage-queues), the [Functions trigger adapter](/guide/transports/azure-functions) and the [Key Vault key provider](/guide/security/key-vault). Verified against: a fake client and the emulator (Service Bus), Azurite (Storage Queues), a fake `CryptographyClient` (Key Vault), a fake `ServiceBusMessageActions` (Functions). Not verified: any real Azure service, Entra ID sign-in, a Functions host, throughput and cost. Not built: a Cosmos DB store, Event Hubs, Azure Monitor export, Blob Storage claim check, Container Apps hosting support. Azure SQL is not verified: the [EF Core store](/guide/stores/entity-framework-core) was tested on SQL Server 2022 on LocalDB and PostgreSQL only. Decision records: [ADR M7](/adr/M7-azure-storage-queues), [ADR M9](/adr/M9-azure-key-vault-key-provider), [ADR M12](/adr/M12-azure-service-bus-and-functions).
:::

This page says which Azure services Sinew works with, how the pieces connect, and where the edges are. The earlier version described an Azure reference architecture with Event Hubs, Cosmos DB, CDC and Blob Storage claim check. None of those exist in the code, so they are removed.

## Definition

Sinew supports Azure through four packages: `Sinew.Transport.AzureServiceBus`, `Sinew.Transport.AzureStorageQueues`, `Sinew.Transport.AzureFunctions` and `Sinew.Messaging.KeyVault`. Each is a separate NuGet package, so the core never depends on an Azure SDK.

## Context

The service keeps its business data and its outbox and inbox in its own database through a store package (`Sinew.Store.PostgreSql`, or `Sinew.Store.EntityFrameworkCore` on SQL Server or PostgreSQL). A transport package carries messages between services. The Azure packages supply the transport, the hosting adapter for Functions and the message-encryption key source.

## Concepts

| Need | Azure service | Package | Notes |
|---|---|---|---|
| Commands, events with topics, ordered by key, dead-letter | Service Bus | `Sinew.Transport.AzureServiceBus` | Entra ID sign-in, existing-topology mode by default |
| Cheap queue, no topics or order | Storage Queues | `Sinew.Transport.AzureStorageQueues` | 48 KiB messages, reject deletes |
| Consumer runs as a Function | Functions (isolated worker) | `Sinew.Transport.AzureFunctions` | Service Bus trigger only; auto-complete off |
| Message-body key protection | Key Vault | `Sinew.Messaging.KeyVault` | Wraps a local data key; `DefaultAzureCredential` only |
| Business data and outbox | Azure Database for PostgreSQL or Azure SQL (neither verified) | `Sinew.Store.PostgreSql`, `Sinew.Store.EntityFrameworkCore` | Verified only against PostgreSQL 17.6 in a container and SQL Server 2022 on LocalDB |

## How it works

A typical Azure service: Orders writes an order and an `AuthorizePayment` command in one PostgreSQL transaction. The relay sends the command to a Service Bus queue. The Payments service consumes it, either through its own receiver or through a Functions trigger, writes its inbox record and results in one transaction, and settles the message. Rejected messages are dead-lettered with their reason and description. The Service Bus guide has the complete flow and the lock and retry behaviour.

No Azure-specific diagram is written. The [Aspire shop sequence](/diagrams/09b-aspire-shop-order-sequence.html) shows the same flow on Storage Queues.

## Using it

- Service Bus: register with `UseAzureServiceBus("<namespace>.servicebus.windows.net", credential, configure)`. See [Azure Service Bus](/guide/transports/azure-service-bus).
- Storage Queues: `UseAzureStorageQueues(connectionString)` or a client factory for managed identity. See [Azure Storage Queues](/guide/transports/azure-storage-queues).
- Functions: `RunReceivers = false`, `AddSinewServiceBusTrigger()`, auto-complete off. See [Azure Functions trigger](/guide/transports/azure-functions).
- Key Vault: `UseKeyVaultKeyProvider(keyUri, wrappedKeysConfiguration, configure)`. See [Key Vault key provider](/guide/security/key-vault).
- Local development: the Aspire shop sample runs on Azurite. For the Service Bus emulator, `UseAzureServiceBusEmulator` registers the transport; the emulator needs you to accept its licence terms. See the Service Bus guide.

## Configuration

Each package has its own options; the pages above list them. Key Vault options (`KeyVaultKeyProviderOptions`): `CacheLifetime` 15 minutes (maximum 24 hours), `CacheCapacity` 64 (1 to 4096), `UnwrapTimeout` 30 seconds, `ManagedIdentityClientId` none, `VerifyOnStartup` true.

## Behaviour under failure

| Failure | What the framework does | What you do |
|---|---|---|
| Service Bus entity missing in the default mode | The host refuses to start and names the entity | Create it, or use `CreateMissing` in development |
| Identity lacks the management right | The topology check fails and says so | Grant Data Owner for the check, or use `ExistingUnchecked` |
| Key Vault unreachable at start | Start fails when `VerifyOnStartup` is true | Fix access, or set it false knowingly |
| Storage Queues message above 48 KiB | The send fails; the outbox row blocks its shard | Shrink the payload; claim check is not built |
| Trigger with auto-complete on | The host completes the message again and fails | Turn auto-complete off |

## Security considerations

Service Bus and Key Vault use Entra ID through `DefaultAzureCredential`; the managed identity is the intended identity in Azure. Roles needed: Service Bus Data Sender and Data Receiver on entities, Data Owner for the management check, Key Vault `unwrapKey` on the key (and `wrapKey` where you create wrapped keys). Storage Queues takes a connection string with a key, or a factory with a credential; Entra ID was not exercised. Scope roles to entities, not the namespace.

## Limits and non-goals

- No real Azure service has been used in verification. The Service Bus emulator and Azurite differ from the services in places, listed in the guides.
- No Cosmos DB store, Event Hubs, Azure Monitor exporter, Blob Storage claim check or Bicep export. OpenTelemetry sources and meters named `Sinew` work with any exporter you add; the Azure Monitor exporter was not verified.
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
