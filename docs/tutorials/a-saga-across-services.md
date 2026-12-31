---
title: "Tutorial 5: A saga across services"
description: Coordinate Orders and Inventory with a saga that confirms an order when stock is reserved and cancels it on failure or timeout.
type: tutorial
area: messaging
verified: 5457b84
---

# Tutorial 5: A saga across services

::: info Status
Built. Tested on .NET 10 with PostgreSQL and Azurite in the Aspire shop sample, which targets `net10.0` only and references the `1.1.0-rc.2` packages. The timeout scenario runs in `tests/AspireShop.Tests`, which needs Docker and is skipped without it. The sample hosts the saga with its own receiver, because it was written for `1.0.0`, which has no saga subscription; later versions have `SubscribeSagas`. Not verified: any real Azure service. See [sagas](/guide/sagas).
:::

An order spans services. Orders places it, Inventory reserves stock, and something must decide the outcome. A saga holds that state and reacts to each event. It takes about 25 minutes.

## What you will build

| Piece | Role |
|---|---|
| `OrderSagaState` | The stored state: order ID and stage |
| `OrderSaga` | Handlers for `OrderPlaced`, `StockReserved`, `StockReservationFailed` and a timeout |
| Saga definition | Correlation by order ID, a timeout and a retention |
| Receiver | Reads the `orders` queue and runs the saga |

## Prerequisites

- Tutorials 3 and 4 done.
- Docker, for the Aspire shop.
- A [saga](/guide/sagas) is a process across services that reacts to events, sends commands and compensates when a step fails.

## 1. Write the saga

Handlers are synchronous and do no I/O. `Send`, `Publish`, `Schedule` and `Complete` only record what to do. The runtime applies the effects in the transaction that saves the state, so a handler that runs again after a version conflict has no side effects.

<<< @/../samples/AspireShop/AspireShop.Notifications/OrderSaga.cs#order-saga{csharp}

Replies can arrive late and in any order, so each handler guards on `Stage`. A `StockReserved` that arrives after the saga cancelled sends a release request instead of confirming.

## 2. Run it in a receiver

The consumer host of `1.0.0` does not run sagas, so the sample hosts the saga with a `MessageConsumer` of its own. A later version replaces this class with one `SubscribeSagas` call ([lightweight sagas](/guide/messaging/lightweight-sagas#register-it)):

<<< @/../samples/AspireShop/AspireShop.Notifications/OrderSagaService.cs#saga-receiver{csharp}

## 3. Register the contracts

The saga schedules its own timeout, so that contract must be registered on a queue the saga reads. `AddSagaTimeouts` does it.

<<< @/../samples/AspireShop/AspireShop.Notifications/NotificationsApp.cs#notifications-messaging{csharp}

## 4. Run the timeout scenario

Start the shop with a short timeout:

```text
dotnet run --project samples/AspireShop/AspireShop.AppHost --launch-profile http -- --Shop:Saga:OrderTimeout=00:00:25
```

### Checkpoint

1. Order an unknown SKU and do not replay it.
2. After about 25 seconds, `GET /orders/{orderId}` on the order API shows the status `cancelled` with the reason `timeout`.
3. Order a stocked SKU instead: the status becomes `confirmed` and the stock falls once.

## What you learned

- A saga is state plus handlers, and every effect is applied with the state save.
- A timeout is a message the saga sends to itself. Completing the saga cancels it.
- A completed saga keeps a tombstone for the retention period, so a late duplicate is still handled.

## Next steps

- Concepts: [sagas](/guide/sagas), [lightweight sagas](/guide/messaging/lightweight-sagas).
- Use case: [Order fulfilment saga](/use-cases/order-fulfilment-saga).
- Design: [saga design](/design/sagas), [Aspire shop design](/guide/samples/aspire-shop-design).
- Next tutorial: [Run on Azure Storage Queues](/tutorials/run-on-azure-queues).
