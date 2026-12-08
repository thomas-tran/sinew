---
title: "Tutorial 4: Consume with the inbox and handle failures"
description: Write Inventory's consumer so a redelivered OrderPlaced is handled once, then set a retry policy, quarantine a message that cannot succeed, and replay it.
type: tutorial
area: messaging
verified: 20cad23
---

# Tutorial 4: Consume with the inbox and handle failures

::: info Status
Built. Tested on .NET 10 and .NET 11 on PostgreSQL and in memory. The quarantine and replay steps run end to end in `tests/AspireShop.Tests`, which needs Docker and is skipped without it. Not verified: any real broker. Decision record: [ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies).
:::

Inventory receives `OrderPlaced` at least once. This tutorial makes the handler safe against duplicates and then deals with a message that cannot succeed. It takes about 25 minutes.

## What you will build

| Piece | Role |
|---|---|
| `ReserveStockHandler` | Writes a reservation in the inbox transaction |
| Failure policy | Retries a failure that may pass, then rejects |
| Quarantine | Keeps a rejected message with its reason |
| Replay | Runs the kept message again after you fix the cause |

## Prerequisites

- Tutorial 3 working.
- The [inbox](/guide/messaging/consumer-and-inbox) is a record, written in the same transaction as the handler's effects, that a message was handled.

## 1. Write the consumer

The consumer host calls this handler for each `OrderPlaced` on the `inventory` subscription. The inbox record and the reservation commit together, so a redelivered message is skipped before the handler runs.

<<< @/../samples/OutboxShop/Inventory.cs#inventory-consumer{csharp}

### Checkpoint

The tutorial 3 program already ran this handler: its second line reported `reservations: 1` for one order.

## 2. Choose what happens on failure

A handler that throws is retried by the failure policy. The default retries with growing delays and then rejects the message as `RetriesExhausted`. This sets the numbers explicitly:

<<< @/../samples/DocSamples/Lifecycle.cs#exponential-retry{csharp}

A message that can never succeed, such as an order for an unknown SKU, should not be retried. The Aspire shop's inventory handler rejects it with a reason:

<<< @/../samples/AspireShop/AspireShop.Inventory/Stock.cs#reserve-stock-handler{csharp}

## 3. Keep what was rejected

With `QuarantineRejected`, a rejected message is written to the store before the broker settles it, so nothing is lost on a transport with no dead-letter queue.

<<< @/../samples/AspireShop/AspireShop.Inventory/InventoryApp.cs#inventory-messaging{csharp}

## 4. Replay after the fix

An operator lists the kept messages, fixes the cause and replays. Replay runs the stored message through the consumer that rejected it. Only a handled message resolves the record, and the actor is recorded.

<<< @/../samples/AspireShop/AspireShop.Inventory/InventoryApp.cs#quarantine-admin{csharp}

### Checkpoint

Start the [Aspire shop](/guide/samples/aspire-shop) and follow scenario 2 of `samples/AspireShop/README.md`:

1. Order a SKU the catalog does not have (`SKU-NEW`).
2. `GET /admin/quarantine` on the inventory service lists one record with the rejection reason.
3. `PUT /admin/products/SKU-NEW` with `{"onHand":10}` adds the product.
4. `POST /admin/quarantine/{quarantineId}/replay` returns an outcome, and the order is confirmed if you replay before the saga timeout.

## What you learned

- The inbox makes a handler's effects happen once per message ID. It does not make delivery exactly once.
- Retry is for failures that may pass. Rejection with a reason is for failures that will not.
- Quarantine keeps the message. An operator decides to replay or discard.

## Next steps

- Concepts: [inbox](/guide/messaging/consumer-and-inbox), [idempotency](/guide/durability/idempotency), [quarantine](/guide/durability/quarantine).
- Guide: [consumer lifecycle and failure policies](/guide/messaging/consumer-lifecycle), [failure behaviour](/guide/operations/failure-behaviour).
- Next tutorial: [A saga across services](/tutorials/a-saga-across-services).
