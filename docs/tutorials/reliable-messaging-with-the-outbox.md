---
title: "Tutorial 3: Reliable messaging with the outbox"
description: Save an order and its OrderPlaced event in one PostgreSQL transaction, then let a relay send it to Inventory.
type: tutorial
area: messaging
verified: 5457b84
---

# Tutorial 3: Reliable messaging with the outbox

::: info Status
Built. Tested on .NET 10 and .NET 11, on PostgreSQL 17.6 in a container and in memory. `samples/OutboxShop` is run by a test. Not verified: any real broker. The transport in this tutorial is in-process. Decision record: [ADR M1](/adr/M1-dispatcher-to-outbox).
:::

Orders must tell Inventory that an order was placed, and a crash must not lose that fact. In this tutorial you write the order and the event in one transaction, and a relay sends the event after the commit. It takes about 20 minutes.

## What you will build

| Piece | Role |
|---|---|
| `OrderPlaced` contract | The integration event with a stable wire name |
| `PlaceOrderHandler` | Writes the order row and stages the event in one transaction |
| Messaging registration | Store, transport, contract and the `inventory` subscription |
| Host | Runs the relay and the inventory receiver |

## Prerequisites

- Tutorial 1 done.
- Docker, for PostgreSQL:

```bash
docker run --rm -d -p 5432:5432 -e POSTGRES_PASSWORD=<choose-a-password> postgres:17.6-alpine
```

An outbox is a table in your own database that holds messages until they are sent. The [durability overview](/guide/durability/) explains it.

## 1. Declare the contract

`[Message]` gives the event a wire name and version. Receivers look the contract up by that name, so you can rename the C# type later.

<<< @/../samples/OutboxShop/Orders.cs#order-placed-contract{csharp}

## 2. Register messaging

<<< @/../samples/OutboxShop/ShopDatabase.cs#register-shop{csharp}

`AddSinewMessaging` needs a store and a transport and throws if either is missing. `Subscribe("orders", "inventory")` declares the consumer you write in tutorial 4, and `UseHost()` runs the relay and the receivers as hosted services.

## 3. Publish in the order transaction

<<< @/../samples/OutboxShop/Orders.cs#place-order-handler{csharp}

The order row and the event commit together or not at all. If you forget `transactions.Use`, the event is staged in a transaction of its own and is no longer atomic with the order. Nothing fails then; watch the counter `sinew.outbox.publish` as described in [publishing integration events](/guide/messaging/publishing-integration-events#when-there-is-no-transaction).

## 4. Start the host

<<< @/../samples/OutboxShop/Program.cs#run-host{csharp}

## 5. Run it

```powershell
dotnet run -c Release --project samples/OutboxShop -- "<connection string>"
```

### Checkpoint

The program prints two lines. The order ID differs on every run, and the counts are read from the tables after Inventory handled the event:

```text
Order <guid> committed with its OrderPlaced event.
Orders: 1, reservations: 1.
```

If the second line never appears, the program gives up after 30 seconds without a reservation.

## What you learned

- `PublishAsync` for an integration event writes to the outbox, not to a broker.
- Delivery is at least once: a crash after the send and before the relay marks the row sends it again with the same message ID.
- The relay and the receivers run in the host.

## Next steps

- Concepts: [outbox](/guide/durability/), [relay](/guide/messaging/outbox-and-relay).
- Guide: [publishing integration events](/guide/messaging/publishing-integration-events), [consumer host](/guide/messaging/consumer-host).
- Use case: [Reliable order placement](/use-cases/reliable-order-placement).
- Next tutorial: [Consume with the inbox and handle failures](/tutorials/consume-with-the-inbox).
