---
title: "Use case: E-commerce part 3, stock reservation"
description: Part 3 of the e-commerce series. Reserve the last unit for exactly one order when checkouts and messages repeat, using an idempotency receipt, the outbox, the inbox and a conditional update.
type: guide
area: messaging
verified: develop da6c56d
---

# Part 3: Two checkouts, one item left

::: info Status
Built. Tested on .NET 10 for the sample (`samples/AspireShop` is `net10.0` only) and on .NET 10 and .NET 11 for the framework behaviour, on PostgreSQL 17.6 and in memory. `tests/AspireShop.Tests` runs a stocked order, an idempotent retry and the quarantine replay against PostgreSQL and Azurite (needs Docker, skipped without it). The last-unit race on this page is not a test in the sample: its outcome follows from the conditional update in `Stock.cs`. The framework tests cover the inbox, the relay lease and the receipt. Not verified: any real broker or cloud service, behaviour under concurrent publishers. Decision records: [ADR M1](/adr/M1-dispatcher-to-outbox), [ADR M3](/adr/M3-consumer-host), [ADR M5](/adr/M5-scheduling-and-idempotency).
:::

Previous: [Part 2: Order access](/use-cases/ecommerce/part-2-order-access). Next: [Part 4: Fulfilment recovery](/use-cases/ecommerce/part-4-fulfilment-recovery).

## Understand the use case

Alice and Bob both see one espresso machine in stock. Each clicks **Place order**. Alice's connection drops before the receipt arrives, so her browser retries. The two shoppers should produce two order IDs. Alice's retry should return her first ID. Exactly one of the two orders should reserve the item.

Part 2 settled who may read each order. This part follows an order across the first service boundary. Sinew handles repeated requests and durable messages. The application's database decides who gets the final unit.

| What happened | What keeps the outcome correct |
|---|---|
| The browser sent the same checkout twice | The route stores an idempotency receipt with the result and returns it for the same caller, key and request. |
| Orders committed, then the process stopped before telling Inventory | The outbox row was committed with the order. A relay sends it after recovery. |
| The queue delivered the reservation request twice | The inbox record commits with the reservation, so the repeat does not run the handler again. |
| Two different orders want the last unit | The conditional `UPDATE` lets one of them succeed. |

The first three are Sinew mechanisms. The fourth is application code. Each of two distinct checkouts has its own receipt and legitimately reaches Inventory, so they compete at the stock row.

## What you will build

| Piece | Service | Role |
|---|---|---|
| Idempotent `POST /orders` | Orders | Stores the first result for a key and returns it on a retry |
| `PlaceOrderHandler` | Orders | Writes the order and stages `OrderPlaced` in the route's transaction |
| Relay | Orders, notifications, inventory | Sends committed outbox rows, at least once |
| `ReserveStockHandler` | Inventory | Reserves stock with one conditional update, in the inbox transaction |

## Prerequisites

- [Part 1](/use-cases/ecommerce/) and [part 2](/use-cases/ecommerce/part-2-order-access).
- The concepts in [reliable order placement](/use-cases/reliable-order-placement): outbox, relay, inbox.

## Build it

1. Require an idempotency key on checkout. A client generates one key per checkout attempt and reuses it with the same request on every retry. AspireShop gives a receipt a 48-hour window, chosen to be longer than a shopper app keeps retrying one attempt.

   <<< @/../samples/AspireShop/AspireShop.OrderApi/OrderApiApp.cs#order-api-routes{csharp}

   The route's executor opens the store transaction. The handler writes the order row on that connection and calls `PublishAsync`, so three records commit together.

   | Record | What it makes durable |
   |---|---|
   | Idempotency receipt | The original result for a retried checkout |
   | Order row | What the store accepted from the shopper |
   | Outbox row carrying `OrderPlaced` | The work that follows acceptance |

   <<< @/../samples/AspireShop/AspireShop.OrderApi/Orders.cs#place-order-handler{csharp}

   The client receives an order ID while stock is still undecided. After the commit the relay sends `OrderPlaced`, and the saga in the notifications service sends `StockReservationRequested` to Inventory.

   A replay of the same key and request by the same caller within the window returns the stored response with the header `Idempotent-Replayed: true`. The same key with a different request gets a 409, and the handler does not run. Another caller sending the same key gets an execution of its own. See [idempotency receipts](/guide/durability/idempotency-receipts).

2. Give Inventory one atomic reservation decision. Reading that a SKU has one unit and then decrementing it in a separate statement creates a race. AspireShop puts the check inside the update. `WHERE sku = @sku AND on_hand >= @quantity` updates a row only when enough stock exists, and `ExecuteNonQueryAsync` returns the number of rows changed.

   <<< @/../samples/AspireShop/AspireShop.Inventory/Stock.cs#reserve-stock-handler{csharp}

   The sample does not change PostgreSQL's isolation level, so the transaction runs at the default Read Committed level. There a competing update waits for the first writer, then re-evaluates the condition on the updated row. With one unit and two requests for one, the winner updates one row. The second updates zero rows. The handler then separates a known SKU with no stock, which is a business answer (`out-of-stock`), from a SKU the catalogue does not have, which is rejected and quarantined ([part 4](/use-cases/ecommerce/part-4-fulfilment-recovery)). The table also has a `CHECK (on_hand >= 0)` as a second guard. See [PostgreSQL transaction isolation](https://www.postgresql.org/docs/17/transaction-iso.html).

3. Let the inbox cover the repeat. For the winner, the stock decrement, the reservation row, the staged `StockReserved` and the inbox record commit in one transaction. If it rolls back, a retry finds no earlier reservation to repeat. With the default inbox strategy, a redelivery of the same message with the same payload skips the handler while the inbox record is retained. In AspireShop the inbox window is 14 days unless `Shop:Retention:Inbox` is set. The same message ID with different content is rejected as `IdConflict`, which exposes a producer bug such as reusing a reservation ID with a changed quantity. See [consumer and inbox](/guide/messaging/consumer-and-inbox).

### What a relay lease protects

Suppose the broker accepts a message and the relay stalls before it marks the outbox row as sent. Another relay takes the shard when the lease expires. The lease carries a **fencing token**, a number that grows with every new acquisition. The old relay's token can no longer mark the row. The new relay sends the same message ID again, and the consumer handles the repeat through its inbox. Delivery is at least once. The inbox protects effects committed in its transaction. An HTTP call or other outside effect needs an operation key and recovery logic of its own. See [outbox and relay](/guide/messaging/outbox-and-relay) and [failure behaviour](/guide/operations/failure-behaviour).

## Design decisions and alternatives

| Decision | Chosen | Alternative | Why |
|---|---|---|---|
| Who decides the last unit | A conditional `UPDATE` in the inbox transaction | Read the count, then write | The check and the write are one statement, so two orders cannot both pass. |
| Availability versus reservation | A catalogue read may be an estimate. The update is the decision. | Trust the read | Between a read and a write another order can take the unit. |
| Duplicate request messages | Inbox record with the reservation | A handler that is idempotent by itself | The inbox covers handlers that are not naturally idempotent. A store-less consumer must be idempotent itself. |
| Out of stock | A business reply, `out-of-stock` | An exception and a retry | Retrying cannot create stock. |
| Unknown SKU | Reject and quarantine | A business reply | It is a data problem, and an operator can fix it and replay. |

## See it in action

Start a fresh AspireShop (see [part 1](/use-cases/ecommerce/)). It seeds `SKU-LOW` with one unit. Assign the order API address to `ORDERS` and the inventory address to `INVENTORY`.

Place Alice's order, then Bob's, each with its own key. Then repeat Alice's request with her key.

```sh
place_order() {
  curl --fail-with-body -sS "$ORDERS/orders" \
    -H 'Content-Type: application/json' \
    -H "X-Demo-Claims: sub=$1;scope=orders.write" \
    -H "Idempotency-Key: $2" \
    -d "{\"sku\":\"SKU-LOW\",\"quantity\":1,\"customerEmail\":\"$1@example.com\",\"shippingAddress\":\"1 Main Street\"}" \
    | jq -er '.orderId'
}

ALICE_ORDER=$(place_order alice series-part3-alice)
BOB_ORDER=$(place_order bob series-part3-bob)
test "$ALICE_ORDER" != "$BOB_ORDER" && echo "two orders"
test "$(place_order alice series-part3-alice)" = "$ALICE_ORDER" && echo "same order on retry"
```

Read both orders with their own identities after the saga has processed the replies. A read made too early can still return `placed`.

```sh
curl --fail-with-body -sS "$ORDERS/orders/$ALICE_ORDER" \
  -H 'X-Demo-Claims: sub=alice;scope=orders.read' | jq '{status,statusReason}'
curl --fail-with-body -sS "$ORDERS/orders/$BOB_ORDER" \
  -H 'X-Demo-Claims: sub=bob;scope=orders.read' | jq '{status,statusReason}'
curl --fail-with-body -sS "$INVENTORY/admin/stock/SKU-LOW" \
  -H 'X-Demo-Claims: sub=ops;role=inventory-admin' | jq '{onHand,reservedOrders}'
```

Expect one order `confirmed`, one `cancelled` with the reason `out-of-stock`, `onHand` of `0` and `reservedOrders` of `1`. The first order to reach Inventory wins, so which shopper wins can vary. This is the result of the application's conditional update. The receipt, outbox and inbox make the workflow around it safe to repeat. The race itself is not a test in the sample, so treat this run as an exercise, not a recorded result.

### The order across services

![Sequence of the Aspire shop order flow: the order API commits an order and stages OrderPlaced, and the notifications and inventory services exchange stock and status messages through queues, each step committing in its own database.](/diagrams/09b-aspire-shop-order-sequence.svg)

[Open the interactive version](/diagrams/09b-aspire-shop-order-sequence.html)

#### Reading the diagram

Read top to bottom. Each arrow is one step in time. Solid arrows are calls, dashed arrows are the relay sending a staged message, and arrows through Azurite are messages between services. The point to take away: every database commit holds the business rows, the dedupe row and the next staged message together, and everything after a commit is retried until it succeeds.

1. The shopper sends `POST /orders` with a key, and the order API claims the receipt.
2. The order API inserts the order, stages `OrderPlaced` and commits. The shopper gets the order ID.
3. The relay sends `OrderPlaced`, and the notifications service receives it.
4. Notifications records the inbox row, starts the saga, stages the stock request and a timeout, and commits.
5. The relay sends `StockReservationRequested`, and Inventory receives it.
6. Inventory records the inbox row, reserves stock, stages `StockReserved` and commits.
7. The relay sends `StockReserved`, and the saga confirms the order and stages the status and notifications.
8. The relay sends `OrderStatusChanged`, and the order API moves the order from `placed` to `confirmed`.

| Step | Who | Committed here | Can fail here |
|---|---|---|---|
| 2 | Order API | Receipt, order, outbox row | Rollback: nothing is staged and the key is free |
| 3, 5, 7, 8 | Relay | Row marked sent | Crash after send: sent again with the same message ID |
| 4, 6, 7 | Consumer | Inbox row, business writes, staged next message | Handler exception: retried, then rejected or quarantined |

## Limits and what is not built

- Delivery is at least once. The inbox protects effects committed in the handler's own transaction, not calls to outside systems.
- Two transactions that stage the same ordering key at once can commit in the opposite order of their sequence numbers ([outbox and relay](/guide/messaging/outbox-and-relay)).
- The inbox, the receipt and the saga tombstone are kept for a window. A duplicate that arrives after the window is not recognised, so size the windows to the longest time a message can be delayed.
- A receipt is scoped to the route, caller and tenant, and a caller who lost access after the first request can still replay that stored response within the window ([idempotency receipts](/guide/durability/idempotency-receipts)).
- AspireShop runs on Azure Storage Queues through Azurite: no per-key ordering and no dead-letter queue. Not verified: a real broker or cloud.
- Not built in Sinew: stock rules. The conditional update is application SQL.

## Next steps

- [Part 4: Fulfilment recovery](/use-cases/ecommerce/part-4-fulfilment-recovery): Inventory cannot recognise a SKU, the order times out, and the late reply needs a decision.
- [Reliable order placement](/use-cases/reliable-order-placement) and [idempotency, end to end](/guide/durability/idempotency).
- Back to [Part 2](/use-cases/ecommerce/part-2-order-access).
