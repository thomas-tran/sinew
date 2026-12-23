---
title: "Use case: E-commerce part 4, fulfilment recovery"
description: Part 4 of the e-commerce series. Handle a reservation that arrives after the store cancelled the order, replay a quarantined message, and call a warehouse so that a lost reply creates no second dispatch.
type: guide
area: messaging
verified: develop da6c56d
---

# Part 4: The reply arrived after we cancelled

::: info Status
Built for the saga, the quarantine and the replay, tested on .NET 10 with PostgreSQL and Azurite in `samples/AspireShop` (`net10.0` only). `tests/AspireShop.Tests` covers the saga timeout and a quarantine replay that confirms the order before the timeout (needs Docker, skipped without it). The walk-through below, a replay after the timeout that ends in a release, is not a test in the sample. The framework's saga tests cover compensation after a late reservation with a different saga class. Treat the results on this page for that run as expected from the code, not as a recorded run. The warehouse part is application code: Sinew has no warehouse adapter, and the simulator is a compiled sample with a test in `tests/DocSamples.Tests`. Not built: subscribing a saga through the consumer host (AspireShop hosts it with a receiver of its own), long-running workflows, a refund and MCP flow. Not verified: any real warehouse, broker or cloud. Decision record: [saga design](/design/sagas).
:::

Previous: [Part 3: Stock reservation](/use-cases/ecommerce/part-3-stock-reservation). This is the last part of the series.

## Understand the use case

The storefront accepts an order. Inventory cannot recognise its SKU, so the order waits. The deadline passes and the store tells the customer it cancelled the order. Later, a support operator fixes the catalogue and replays the reservation request. Inventory reserves the item and reports success.

The store already made its decision. It should keep this order cancelled and put the item back into stock. The second half of the page returns to the confirmed order from [part 3](/use-cases/ecommerce/part-3-stock-reservation) and shows how an application can call a warehouse that may lose a reply.

A **quarantine** holds a rejected message with its reason so an operator can investigate and replay it. The **saga** records the order's decision. Repairing a message lets Inventory finish the original request. The saga decides whether the result still applies to the order.

| Inventory outcome | What the sample does |
|---|---|
| A known SKU has no stock | Treats it as a business result and cancels with `out-of-stock` |
| The SKU is not in the catalogue | Rejects the request as `unknown-sku`, and the subscription quarantines it for an operator |
| No answer arrives before the deadline | Cancels with the reason `timeout` and asks for a release |
| A reservation succeeds after the cancellation | Asks Inventory to release it and keeps the order cancelled |

## What you will build

| Piece | Role |
|---|---|
| `OrderSaga` stages | `Placed`, `Confirmed` and `Cancelled`, guarded in every handler |
| Release request | Gives stock back for an order that was cancelled |
| Quarantine admin endpoints | List, replay and discard rejected messages, behind an admin policy |
| Warehouse call with a stable request ID | An application pattern, not Sinew code, that survives a lost reply |

## Prerequisites

- [Part 3](/use-cases/ecommerce/part-3-stock-reservation) and the running sample from [part 1](/use-cases/ecommerce/).
- [Order fulfilment saga](/use-cases/order-fulfilment-saga) for the saga as a single topic, and [sagas](/guide/sagas).

## Build it

1. Write the saga so each handler checks the stage. The reply handler for `StockReserved` confirms a `Placed` order and sends a release request for a `Cancelled` one. On a timeout the saga cancels a still-placed order and sends a release request in case Inventory has already acted or will later.

   <<< @/../samples/AspireShop/AspireShop.Notifications/OrderSaga.cs#order-saga{csharp}

   Completing a saga does not delete it. Sinew keeps the state as a tombstone for the retention window, so a late message still finds the decision. AspireShop sets the window to the inbox window (14 days unless `Shop:Retention:Inbox` is set). After the tombstone is purged, the `NotFound<StockReserved>` handler sends a release request instead. The sample hosts the saga with a receiver of its own. See [sagas](/guide/sagas).

2. Make the release safe to repeat. Inventory deletes the reservation and uses the removed row to restore stock in one statement. After a successful release no reservation row is left, so a second request adds nothing. A release for an order with no reservation also changes nothing.

   <<< @/../samples/AspireShop/AspireShop.Inventory/Stock.cs#release-stock-handler{csharp}

3. Keep a cancelled order final. The order API updates the status only while it is still `placed`, so a repeated or late status message cannot flip a decision.

   <<< @/../samples/AspireShop/AspireShop.OrderApi/Orders.cs#order-status-handler{csharp}

4. Expose quarantine to operators behind a policy. Sinew records the actor with the outcome and the time but does not check who it is. The policy on the group decides who may replay or discard.

   <<< @/../samples/AspireShop/AspireShop.Inventory/InventoryApp.cs#quarantine-admin{csharp}

### Calling a warehouse (application code)

Not built in Sinew; application code. Sinew has no warehouse adapter and no shipment status. The pattern below is the part that matters when you write one: choose and store the request ID before the call, and resolve a lost reply by asking about that same ID.

The simulator accepts each request ID once and can lose the reply.

<<< @/../samples/DocSamples/WarehouseDispatch.cs#warehouse-simulator{csharp}

The worker submits, and on a timeout looks up the existing dispatch by the same ID instead of submitting again.

<<< @/../samples/DocSamples/WarehouseDispatch.cs#dispatch-with-stable-id{csharp}

`tests/DocSamples.Tests/WarehouseDispatchTests.cs` shows that a lost reply is recovered and a retry creates no second dispatch. In an integrated store, persist the dispatch intent and the request ID in the transaction that accepts the order, call the warehouse from a worker, and reconcile any unknown outcome through the partner's status API or an operator queue. Show **Dispatched** only when the warehouse reports the shipment. Keep stock, payment and shipment status separate.

## Design decisions and alternatives

| Decision | Chosen | Alternative | Why |
|---|---|---|---|
| Late reservation | Keep a tombstone, then release through `NotFound` | Drop the message | Stock is never held for a cancelled order. |
| Timeout | A timeout message the saga stages in its own transaction | A polling job | It survives a restart, and completing the saga cancels it. |
| Compensation | A release request that is safe to repeat | A cross-service rollback | There is no cross-service transaction. |
| Unknown SKU | Quarantine and replay | Treat it as out of stock | A missing product is a data problem. Once fixed, the original request can finish. |
| Warehouse call | A stable request ID stored before the call | Retry blindly | A retry after a lost reply must not create a second dispatch. |

## See it in action

Start AspireShop with a short saga timeout. Assign the order API address to `ORDERS` and the inventory address to `INVENTORY`.

```sh
dotnet run --project samples/AspireShop/AspireShop.AppHost --launch-profile http -- \
  --Shop:Saga:OrderTimeout=00:00:25
```

Place an order for a SKU the catalogue does not have, then list the active quarantine records for the reason `unknown-sku` and read the order.

```sh
ORDER_ID=$(curl --fail-with-body -sS "$ORDERS/orders" \
  -H 'Content-Type: application/json' \
  -H 'X-Demo-Claims: sub=alice;scope=orders.write' \
  -H 'Idempotency-Key: series-part4-late' \
  -d '{"sku":"SKU-LATE","quantity":1,"customerEmail":"alice@example.com","shippingAddress":"1 Main Street"}' \
  | jq -er '.orderId')

curl --fail-with-body -sS "$INVENTORY/admin/quarantine" \
  -H 'X-Demo-Claims: sub=ops;role=inventory-admin' \
  | jq '.[] | select(.reason == "unknown-sku" and .status == "active") | .quarantineId'

curl --fail-with-body -sS "$ORDERS/orders/$ORDER_ID" \
  -H 'X-Demo-Claims: sub=alice;scope=orders.read' | jq '{status,statusReason}'
```

Repeat the reads until a quarantine ID appears and the order shows `cancelled` with the reason `timeout`. Assign the ID to `QUARANTINE_ID`, add the SKU and replay the message.

```sh
curl --fail-with-body -sS -X PUT "$INVENTORY/admin/products/SKU-LATE" \
  -H 'X-Demo-Claims: sub=ops;role=inventory-admin' \
  -H 'Content-Type: application/json' -d '{"onHand":5}'

curl --fail-with-body -sS -X POST "$INVENTORY/admin/quarantine/$QUARANTINE_ID/replay" \
  -H 'X-Demo-Claims: sub=ops;role=inventory-admin' | jq '.outcome'

curl --fail-with-body -sS "$INVENTORY/admin/stock/SKU-LATE" \
  -H 'X-Demo-Claims: sub=ops;role=inventory-admin' | jq '{onHand,reservedOrders}'
```

Expected from the code: the replay prints `"Handled"`, the reservation succeeds and the saga then sends a release. After the release handler runs, stock returns to five units with no reservation, and the order still reads `cancelled`. Read the stock again if it shows four for a moment. For a second run, use the default timeout and replay promptly: the reservation then arrives while the order is `placed`, and the order becomes `confirmed`. That second path is the scenario `tests/AspireShop.Tests` covers.

### The failure paths

![Failure paths of the order flow: the order saga starts, requests a stock reservation, handles StockReserved, times out and releases stock, and a rejected reserve request goes to quarantine where an operator fixes the data and replays it.](/diagrams/09c-aspire-shop-failure-paths.svg)

<DiagramInteractive name="09c-aspire-shop-failure-paths" />

#### Reading the diagram

Lanes are the order saga, the inventory consumer, and quarantine with the operator. Arrows are messages or timers. The failure branches are the rejection into quarantine and the replay back, and the timer that leads to a cancel and a release. The point to take away: every failure path ends in a compensation message or in a record an operator can act on, never in silence.

| Failure | Detection | Recovery |
|---|---|---|
| Reserve request rejected | The handler rejects the message | It is parked in quarantine. An operator fixes the data and replays it. |
| Reservation never answered | The saga timeout fires | The saga cancels the order and sends a release |
| Reservation arrives after the cancel | The saga is in the `Cancelled` stage | The saga sends a release, and Inventory restores the stock |
| Release arrives before the reservation | The release finds no reservation | It changes nothing. The later reservation triggers a second release. |

The framework's tests cover quarantine and the saga: [quarantine tests](https://github.com/thomas-tran/sinew/blob/develop/tests/Sinew.Messaging.Tests/Lifecycle/QuarantineConsumerTests.cs) and [checkout saga tests](https://github.com/thomas-tran/sinew/blob/develop/tests/Sinew.Messaging.Tests/Checkout/CheckoutSagaTests.cs).

## Limits and what is not built

- The sample uses `1.0.0`, whose consumer host does not subscribe sagas (`SubscribeSagas` came later). The quarantine endpoints of the inventory service do not cover the saga's queue.
- Saga handlers are synchronous and cannot do I/O.
- A late reservation is only compensated while the saga record or its tombstone exists, or through the `NotFound` handler afterwards. Keep the retention longer than the latest a reply can arrive, including operator replay ([sagas](/guide/sagas)).
- Not built in Sinew; application code: the warehouse adapter, dispatch status tracking, payment confirmation and refunds.
- Not built: MCP tools, `Sinew.AI`, and paying a refund. [AI agents and MCP tools](/guide/ai) lists what exists for agent callers, and [refunds with an AI assistant](/use-cases/refunds-with-an-ai-assistant) shows the access rules for a refund that an assistant prepares and a person approves.
- Not verified: any real warehouse, broker or cloud, and the replay-after-timeout run described above.

## Next steps

- [Sagas](/guide/sagas), [quarantine](/guide/durability/quarantine) and [failure behaviour](/guide/operations/failure-behaviour).
- [Runbook: blocked outbox shard](/guide/operations/outbox-runbook).
- [Order fulfilment saga](/use-cases/order-fulfilment-saga) for the single-topic version.
- Back to the start of the series: [Part 1](/use-cases/ecommerce/).
