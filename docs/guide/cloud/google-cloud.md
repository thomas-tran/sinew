---
title: Google Cloud
description: Sinew has no Google Cloud transport, store or hosting support; this page says what exists.
type: concept
area: transports
verified: af13b92
---

# Google Cloud

::: info Status
Not built. There is no Google Pub/Sub, Firestore, Spanner, Cloud Run or Cloud Monitoring support. Nothing on this page is a feature. Built today: [Azure Service Bus](/guide/transports/azure-service-bus), [Azure Storage Queues](/guide/transports/azure-storage-queues), [in-memory](/guide/transports/in-memory), the PostgreSQL and EF Core stores, and the Key Vault key provider.
:::

## Definition

Running Sinew on Google Cloud would need a Google transport and store. Neither exists. The earlier version of this page described a reference architecture; it was a design, not code.

## Context

The delivery order and what is not built are in the [roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md) and [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md).

## What to do today

- The core runs anywhere .NET runs. The PostgreSQL store was verified only against PostgreSQL 17.6 in a container, not against Cloud SQL or AlloyDB.
- There is no Google transport. Write an adapter against the [Transport SPI](/design/transport-spi) and run the conformance kit.
- OpenTelemetry sources and meters named `Sinew` work with any exporter ([Observability](/guide/observability)); a Google exporter was not verified.

## Related

- [Transports overview](/guide/transports/)
- [Google Pub/Sub](/guide/transports/google-pubsub)
- [Azure](/guide/cloud/azure)
