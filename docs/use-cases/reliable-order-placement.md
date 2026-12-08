---
title: "Use case: Reliable order placement"
description: Save an order and tell Inventory about it so that a crash loses nothing and a resend reserves stock once, using the outbox and the inbox.
type: guide
area: messaging
verified: 20cad23
---

# Use case: Reliable order placement

::: info Status
Built. Tested on .NET 10 and .NET 11, on PostgreSQL 17.6 and in memory. `samples/OutboxShop` is run by a test, and `tests/AspireShop.Tests` runs the same flow through three services with PostgreSQL and Azurite (needs Docker, skipped without it). Not verified: any real broker or cloud. Decision records: [ADR M1](/adr/M1-dispatcher-to-outbox), [ADR M2](/adr/M2-outbox-ordering), [ADR M3](/adr/M3-consumer-host).
:::

## Understand the use case

A customer places an order. Orders saves it, and Inventory must reserve stock. Doing the two as "save, then publish" loses the event when the process stops between them. Publishing first and saving second sends events for orders that never existed. Retrying a publish creates duplicates, and a duplicate reserves stock twice.

Sinew solves this with two records in two databases:

- The **outbox** in Orders' database holds the event, committed with the order. A relay sends it afterwards.
- The **inbox** in Inventory's database records that the event was handled, committed with the reservation.

The guarantee is at least once delivery with effectively once handling for work done in the handler's own store transaction. It is never at most once.

## What you will build

| Piece | Service | Role |
|---|---|---|
| `PlaceOrderHandler` | Orders | Writes the order and stages `OrderPlaced` in one transaction |
| Relay | Orders | Sends committed outbox rows to the transport |
| `ReserveStockHandler` | Inventory | Reserves stock in the inbox transaction |
| Idempotent HTTP POST | Orders (Aspire shop) | Returns the first order for a repeated `Idempotency-Key` |

## Prerequisites

- .NET 10 SDK and Docker (PostgreSQL).
- [Tutorial 3](/tutorials/reliable-messaging-with-the-outbox) and [tutorial 4](/tutorials/consume-with-the-inbox), or comfort with the terms [outbox](/guide/durability/), [relay](/guide/messaging/outbox-and-relay) and [inbox](/guide/messaging/consumer-and-inbox).

## Build it

1. Declare the contract with a wire name and version.

   <<< @/../samples/OutboxShop/Orders.cs#order-placed-contract{csharp}

2. Register messaging with a PostgreSQL store, a transport, the contract and the `inventory` subscription.

   <<< @/../samples/OutboxShop/ShopDatabase.cs#register-shop{csharp}

3. Publish in the transaction that holds the order.

   <<< @/../samples/OutboxShop/Orders.cs#place-order-handler{csharp}

4. Write the consumer. Its effects commit with the inbox record.

   <<< @/../samples/OutboxShop/Inventory.cs#inventory-consumer{csharp}

5. Start the host, which runs the relay and the receiver.

   <<< @/../samples/OutboxShop/Program.cs#run-host{csharp}

6. Make the HTTP entry point safe to retry. A repeated `POST` with the same `Idempotency-Key` returns the first result and does not run the handler again. The Aspire shop's `POST /orders` works this way and publishes nothing the second time.

   <<< @/../samples/DocSamples/HttpIdempotency.cs#idempotent-route{csharp}

## Design decisions and alternatives

| Decision | Chosen | Alternative | Why | Record |
|---|---|---|---|---|
| Where the event is written | Outbox row in the business transaction | Publish to the broker after commit | The alternative loses the event on a crash between the two steps | [ADR M1](/adr/M1-dispatcher-to-outbox) |
| Send order | Commit order within a shard | Insert order | Sequence numbers are drawn at commit, so rows of one key go out in commit order | [ADR M2](/adr/M2-outbox-ordering) |
| Duplicate handling | Inbox record in the handler's transaction | Handler written to be idempotent by itself | The inbox works for handlers that are not naturally idempotent; a store-less consumer must be idempotent itself | [ADR M3](/adr/M3-consumer-host) |
| HTTP retries | Idempotency receipt keyed by `Idempotency-Key` | Client-side retry only | The server returns the stored result and does not run the work again | [ADR M5](/adr/M5-scheduling-and-idempotency) |
| Store | PostgreSQL, or EF Core for SQL Server and PostgreSQL | In-memory | In-memory is for tests; it loses everything on restart | [Stores](/guide/stores/) |

## See it in action

Run the sample against PostgreSQL:

```powershell
dotnet run -c Release --project samples/OutboxShop -- "<connection string>"
```

Expected output (the order ID differs on every run):

```text
Order <guid> committed with its OrderPlaced event.
Orders: 1, reservations: 1.
```

The failure rows below each have an automated test, on the in-memory store and on PostgreSQL ([publishing integration events](/guide/messaging/publishing-integration-events#what-happens-when-something-fails)).

| Failure | Outcome |
|---|---|
| The order transaction rolls back | No event was committed, so nothing is sent |
| The process stops after commit, before the send | A relay, including one in a restarted process, sends the row |
| The relay stops after the broker accepted the batch | The row is sent again with the same message ID, and the inbox runs the handler once |

For the quarantine demo, start the [Aspire shop](/guide/samples/aspire-shop), order an unknown SKU (`SKU-NEW`), list `GET /admin/quarantine` on the inventory service, add the product and replay. The expected result is one quarantine record with a reason, then a replay outcome and a confirmed order. Metrics to watch: `sinew.outbox.publish` for staging, and the relay and consumer metrics in the [metrics reference](/reference/metrics).

## Limits and what is not built

- Delivery is at least once, never exactly once.
- Not verified against a real broker.
- Two transactions that stage the same ordering key at once can commit in the opposite order of their sequence numbers ([outbox and relay](/guide/messaging/outbox-and-relay#limits-today)).
- A saga cannot yet be subscribed by the consumer host; see the [saga use case](/use-cases/order-fulfilment-saga).
- Not built: `PublishToTopicAsync`, best-effort delivery, remote commands through `SendAsync`, Kafka and RabbitMQ transports.

## Next steps

- [Failure behaviour](/guide/operations/failure-behaviour) and the [outbox runbook](/guide/operations/outbox-runbook).
- [Order fulfilment saga](/use-cases/order-fulfilment-saga) for the decision across services.
- [Idempotency receipts](/guide/durability/idempotency-receipts) and [quarantine](/guide/durability/quarantine).
