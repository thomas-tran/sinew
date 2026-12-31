---
title: "Use case: Order fulfilment saga"
description: Decide the outcome of an order across Orders and Inventory with a saga that confirms on a reservation, cancels on failure or timeout, and gives late stock back.
type: guide
area: messaging
verified: 5457b84
---

# Use case: Order fulfilment saga

::: info Status
Built. Tested on .NET 10 with PostgreSQL and Azurite in `samples/AspireShop`, which targets `net10.0` only and references the `1.1.0-rc.2` packages. The scenarios run in `tests/AspireShop.Tests`, which needs Docker and is skipped without it. Not built: subscribing a saga through the consumer host (the sample hosts it with its own receiver). Not verified: any real Azure service. Design record: [saga design](/design/sagas).
:::

## Understand the use case

An order is accepted before stock is known. Inventory may answer yes, answer no, or answer late, for example because its copy of the request waited in quarantine. Someone has to decide, once, whether the order is confirmed or cancelled, tell the customer, and make sure stock reserved after a cancellation is released.

A [saga](/guide/sagas) holds that decision. It stores a small state per order, reacts to each reply, and sends commands or events in response. It also schedules a timeout to itself, so silence ends in a decision.

## What you will build

| Piece | Role |
|---|---|
| `OrderSaga` | Starts on `OrderPlaced`, asks Inventory for stock, confirms or cancels |
| Timeout | Cancels the order if nobody answers in time |
| Release request | Gives back stock that was reserved after the cancellation |
| Receiver | Reads the `orders` queue and runs the saga |
| Batch writer | Writes the resulting notifications in batches |

## Prerequisites

- Docker and the .NET 10 SDK.
- [Tutorial 5](/tutorials/a-saga-across-services) and the [reliable order placement](/use-cases/reliable-order-placement) use case, which supplies `OrderPlaced`.

## Build it

1. Define the state and the saga. Handlers are synchronous and do no I/O, and their effects are applied with the state save.

   <<< @/../samples/AspireShop/AspireShop.Notifications/OrderSaga.cs#order-saga{csharp}

2. Host the saga with a receiver of its own on the `orders` queue.

   <<< @/../samples/AspireShop/AspireShop.Notifications/OrderSagaService.cs#saga-receiver{csharp}

3. Register the contracts, including the saga's timeout message.

   <<< @/../samples/AspireShop/AspireShop.Notifications/NotificationsApp.cs#notifications-messaging{csharp}

4. Make Inventory reject what can never succeed and keep it, so an operator can fix and replay.

   <<< @/../samples/AspireShop/AspireShop.Inventory/Stock.cs#reserve-stock-handler{csharp}

5. Write the notifications in batches of up to 50 messages or one second.

   <<< @/../samples/AspireShop/AspireShop.Notifications/NotificationWriter.cs#notification-writer{csharp}

## Design decisions and alternatives

| Decision | Chosen | Alternative | Why |
|---|---|---|---|
| Who decides | A saga with stored state | Each service reacts on its own | One place holds the order's stage, so late replies are guarded |
| Silence | A timeout the saga schedules to itself | A polling job | The timeout is a stored message and survives a restart; completing the saga cancels it |
| Late reservation | Keep a tombstone for the retention window, then release through `NotFound` | Drop the message | Stock is never held for an order that was cancelled |
| Failure of a step | Compensate with `StockReleaseRequested` | Roll back across services | There is no cross-service transaction |
| Hosting | Own `MessageConsumer` | Consumer host | The host does not subscribe sagas yet |

Related records: [Aspire shop design](/guide/samples/aspire-shop-design), [lightweight sagas](/guide/messaging/lightweight-sagas), [workflows](/guide/workflows) (not built).

## See it in action

Start the shop with a short timeout:

```text
dotnet run --project samples/AspireShop/AspireShop.AppHost --launch-profile http -- --Shop:Saga:OrderTimeout=00:00:25
```

Expected results, from `samples/AspireShop/README.md`:

| Scenario | Request | Result |
|---|---|---|
| Stocked SKU | Place an order for `SKU-1`, then `GET /orders/{orderId}` | Status `confirmed`; `SKU-1` loses the quantity once |
| Unknown SKU, no replay | Place an order for `SKU-NEW` and wait for the timeout | Status `cancelled` with the reason `timeout` |
| Unknown SKU, replayed in time | Add the product with `PUT /admin/products/SKU-NEW`, then replay the quarantined message | The order is confirmed |

The quarantine endpoints are on the inventory service and need the `inventory-admin` role. The saga's own queue is not covered by them: the saga consumer parks rejected messages, and they can be listed and discarded but not replayed.

Telemetry: the saga, relay and consumer metrics are in the [metrics reference](/reference/metrics). The dashboard pages were not inspected during the manual run, so what they show is not verified.

## Limits and what is not built

- The sample uses `1.0.0` and wires the saga's receiver itself. Later versions have [`SubscribeSagas`](/guide/messaging/lightweight-sagas#register-it).
- Saga handlers are synchronous and cannot do I/O.
- Storage Queues has no per-key order and no dead-letter queue, so the sample guards on `Stage` and quarantines.
- Not built: long-running workflows (see [workflows](/guide/workflows)).
- Nothing was run in a cloud.

## Next steps

- [Sagas](/guide/sagas) and [saga design](/design/sagas).
- [Runbook: blocked outbox shard](/guide/operations/outbox-runbook) and [failure behaviour](/guide/operations/failure-behaviour).
- [Tutorial 6: Run on Azure Storage Queues](/tutorials/run-on-azure-queues).
