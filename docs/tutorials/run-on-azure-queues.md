---
title: "Tutorial 6: Run on Azure Storage Queues"
description: Replace the in-process transport with Azure Storage Queues on Azurite, then see the Azure Service Bus registration that replaces it in a real deployment.
type: tutorial
area: transports
verified: 5457b84
---

# Tutorial 6: Run on Azure Storage Queues

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: a fake client and Azurite. Not verified: a real storage account and any real Azure Service Bus namespace. The Service Bus code on this page is compiled but no sample runs it. Decision records: [ADR M7](/adr/M7-azure-storage-queues), [ADR M12](/adr/M12-azure-service-bus-and-functions).
:::

So far events moved in process. Services in different processes need a broker. This tutorial moves `OrderPlaced` onto Azure Storage Queues, run locally on Azurite, and shows the change for Service Bus. It takes about 20 minutes.

## What you will build

| Piece | Role |
|---|---|
| Registration | In-memory store plus the Storage Queues transport |
| `Orders.PlaceAsync` | Stages the event in a store transaction |
| Inventory consumer and receiver | Reads the queue and reserves stock |

## Prerequisites

- Tutorials 3 and 4 done.
- Docker, for Azurite:

```bash
docker run --rm -d -p 10001:10001 mcr.microsoft.com/azure-storage/azurite azurite-queue --queueHost 0.0.0.0 --skipApiVersionCheck
```

## 1. Register the transport

The destination `orders` becomes the queue `shop-orders`, because the prefix is added to every destination.

<<< @/../samples/StorageQueuesShop/Shop.cs#register-shop{csharp}

## 2. Stage the event

<<< @/../samples/StorageQueuesShop/Shop.cs#place-order{csharp}

## 3. Consume it

<<< @/../samples/StorageQueuesShop/Shop.cs#inventory-consumer{csharp}

<<< @/../samples/StorageQueuesShop/Shop.cs#subscribe-inventory{csharp}

Storage Queues has no dead-letter queue, so a rejected message is deleted by the queue. Turn on quarantine, as in tutorial 4, to keep it.

## 4. Run it

```powershell
dotnet run -c Release --project samples/StorageQueuesShop
```

### Checkpoint

```text
Order <guid> staged with its OrderPlaced event.
Reserved orders: 1.
```

## 5. Move to Azure Service Bus

Only the registration changes. Commands go to queues, and events go to topics with one subscription per consumer. With no credential given, the transport signs in with `DefaultAzureCredential`.

<<< @/../samples/DocSamples/ServiceBus.cs#register-service-bus{csharp}

No sample runs this block. [Azure Service Bus](/guide/transports/azure-service-bus) covers topology modes and limits.

## What you learned

- A transport is chosen in the registration. Handlers and contracts do not change.
- Storage Queues has no per-key order and no dead-letter queue, and the adapter refuses an ordered subscription.
- Service Bus adds topics for fan-out and sessions for order.

## Next steps

- Concepts: [transports](/guide/transports/), [stores](/guide/stores/).
- Guide: [Azure Storage Queues](/guide/transports/azure-storage-queues), [Azure Service Bus](/guide/transports/azure-service-bus), [Azure](/guide/cloud/azure).
- Operations: [failure behaviour](/guide/operations/failure-behaviour), [observability](/guide/observability).
- Use case: [Reliable order placement](/use-cases/reliable-order-placement).
