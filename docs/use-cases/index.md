---
title: Use cases
description: Worked scenarios, reliable order placement, an order fulfilment saga, a migration from MediatR, refunds with an AI assistant and a four-part e-commerce series, each with the steps, the design decisions and what is not built.
type: guide
area: introduction
verified: 20cad23
---

# Use cases

::: info Status
Built. Tested on .NET 10 and .NET 11. Each use case is written only from compiled samples and their tests. Not verified: any real cloud service. The status of each part is on the use case page.
:::

A tutorial teaches a feature. A use case starts from a problem you have and shows one way to solve it, why that way, and where it stops. Every use case page has the same headings:

1. Understand the use case
2. What you will build
3. Prerequisites
4. Build it
5. Design decisions and alternatives
6. See it in action
7. Limits and what is not built
8. Next steps

| Use case | Problem | Samples |
|---|---|---|
| [Reliable order placement](/use-cases/reliable-order-placement) | An order must never be saved without telling Inventory, and a resend must not reserve stock twice | `samples/OutboxShop`, `samples/AspireShop` |
| [Order fulfilment saga](/use-cases/order-fulfilment-saga) | An order needs a decision across services, including when nobody answers | `samples/AspireShop` |
| [Migrating from MediatR](/use-cases/migrating-from-mediatr) | An existing MediatR code base must move without a rewrite | `samples/Migration.FromMediatR` |
| [Refunds with an AI assistant](/use-cases/refunds-with-an-ai-assistant) | An AI assistant may prepare a refund, but only an approved person may approve it, on every way in | `samples/DocSamples` |
| [E-commerce series](/use-cases/ecommerce/) | One order end to end: checkout, access, last-unit stock reservation and recovery from a late answer, in four parts | `samples/AspireShop` |

The e-commerce series reads in order: [part 1](/use-cases/ecommerce/), [part 2](/use-cases/ecommerce/part-2-order-access), [part 3](/use-cases/ecommerce/part-3-stock-reservation) and [part 4](/use-cases/ecommerce/part-4-fulfilment-recovery). It links to the single-topic pages above instead of repeating them.

Choose by the question you have. If you are not sure Sinew fits at all, read [choosing Sinew](/introduction/choosing) first. If you want to learn the pieces in order, use the [tutorials](/tutorials/).
