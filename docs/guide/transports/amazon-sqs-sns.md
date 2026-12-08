---
title: Amazon SQS and SNS
description: Amazon SQS and SNS is not built; this page says what to use today and where it sits on the roadmap.
type: concept
area: transports
verified: af13b92
---

# Amazon SQS and SNS

::: info Status
Not built. Not built: there is no Amazon SQS or SNS transport package. Nothing on this page is a feature. Built transports: [Azure Service Bus](/guide/transports/azure-service-bus), [Azure Storage Queues](/guide/transports/azure-storage-queues) and [in-memory](/guide/transports/in-memory).
:::

## Definition

A transport is the adapter between Sinew and a broker ([glossary](/reference/glossary)). The Amazon SQS and SNS adapter does not exist, so a Sinew service cannot send to or receive from it through a supported package.

## Context

Amazon is in the third delivery step, after the Azure stack. The delivery order and what is not built are in the [roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md) and [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md).

## What to do today

- Use a built transport. For a queue with topics, ordering by session and dead-lettering, use [Azure Service Bus](/guide/transports/azure-service-bus). For a cheap queue without those, use [Azure Storage Queues](/guide/transports/azure-storage-queues).
- To write your own adapter, implement `ITransport` and run the conformance kit. See [Transport SPI design](/design/transport-spi).
- Capabilities, limits and settings of this broker are not documented here because no code uses them.

## Related

- [Transports overview](/guide/transports/)
- [Transport SPI design](/design/transport-spi)
