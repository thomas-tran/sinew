---
title: AWS
description: Sinew has no Amazon Web Services transport, store or hosting support; this page says what exists.
type: concept
area: transports
verified: af13b92
---

# AWS

::: info Status
Not built. There is no Amazon SQS, SNS, DynamoDB, Lambda or CloudWatch support. Nothing on this page is a feature. Built today: [Azure Service Bus](/guide/transports/azure-service-bus), [Azure Storage Queues](/guide/transports/azure-storage-queues), [in-memory](/guide/transports/in-memory), the PostgreSQL and EF Core stores, and the Key Vault key provider.
:::

## Definition

Running Sinew on AWS would need an AWS transport and store. Neither exists. The earlier version of this page described a complete AWS reference architecture; it was a design, not code.

## Context

The delivery order and what is not built are in the [roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md) and [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md).

## What to do today

- The core (dispatch, outbox, inbox, sagas) runs anywhere .NET runs. The PostgreSQL store is provider-neutral in its code, but it was verified only against PostgreSQL 17.6 in a container, not against Amazon RDS or Aurora.
- There is no AWS transport. Write an adapter against the [Transport SPI](/design/transport-spi) and run the conformance kit.
- OpenTelemetry sources and meters named `Sinew` work with any exporter ([Observability](/guide/observability)); an AWS exporter was not verified.

## Related

- [Transports overview](/guide/transports/)
- [Amazon SQS and SNS](/guide/transports/amazon-sqs-sns)
- [Azure](/guide/cloud/azure)
