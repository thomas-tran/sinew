---
title: "Use case: Build a reliable e-commerce order flow"
description: Part 1 of the e-commerce series. Take one checkout route from a MediatR store to Sinew, save the order and its event together, and run the same flow in AspireShop.
type: guide
area: messaging
verified: develop da6c56d
---

# Build a reliable e-commerce order flow

::: info Status
Built. Tested on .NET 10: `samples/AspireShop` targets `net10.0` only and was not built or run for .NET 11. `tests/AspireShop.Tests` runs the checkout, the idempotent retry, the quarantine replay and the saga timeout against PostgreSQL and Azurite containers (needs Docker, skipped without it). Not verified: any real cloud service, any broker, and the exact walk-throughs on these pages beyond the scenarios in that test project and the sample README. Not built in Sinew: a warehouse adapter, payment and refund modules, an MCP server and any `Sinew.AI` package. Those are application code, or do not exist, and are marked where they appear. Decision records: [ADR M1](/adr/M1-dispatcher-to-outbox), [ADR M5](/adr/M5-scheduling-and-idempotency).
:::

This is part 1 of a four-part series. The parts follow one order through a store:

| Part | Question | Page |
|---|---|---|
| 1 | How do I move checkout onto Sinew and make saving an order and telling Inventory one step? | This page |
| 2 | What stops one shopper from reading another shopper's order, and where does a permission change show up in review? | [Part 2: Order access](/use-cases/ecommerce/part-2-order-access) |
| 3 | When two shoppers want the last unit, who gets it, even if requests and messages repeat? | [Part 3: Stock reservation](/use-cases/ecommerce/part-3-stock-reservation) |
| 4 | What happens when an answer arrives after the store has decided, and how does a warehouse call survive a lost reply? | [Part 4: Fulfilment recovery](/use-cases/ecommerce/part-4-fulfilment-recovery) |

The series builds on the existing use cases and does not repeat them: [reliable order placement](/use-cases/reliable-order-placement), [order fulfilment saga](/use-cases/order-fulfilment-saga) and [migrating from MediatR](/use-cases/migrating-from-mediatr).

## Understand the use case

A customer buys the last espresso machine. Their browser retries after a network interruption. The store has to return the same order, reserve the machine for one customer, and show whether the order is confirmed. Later, a warehouse misses a dispatch update and a promised replacement fails to arrive.

When checkout succeeds, two things must happen. Orders must save the order, and Inventory must hear that stock is needed. If the API restarts between the two, the customer holds an order number while Inventory has no work to do. Sinew's [transactional outbox](/guide/durability/) lets Orders save the order and the event in one database transaction. A relay sends the event afterwards, including after a restart.

| What goes wrong | What the store does with Sinew | Part |
|---|---|---|
| The browser resends checkout after losing the response | The route returns the stored result when the same caller sends the same request and `Idempotency-Key` within the window. A different request under that key gets a 409. | 1 and [3](/use-cases/ecommerce/part-3-stock-reservation) |
| A shopper asks for an order that is not theirs | A resource authorizer returns not found, the same answer as for an unknown order. | [2](/use-cases/ecommerce/part-2-order-access) |
| Inventory receives the same reservation message again | The inbox record commits with the reservation, so the repeat has no extra stock effect for the work in that transaction. | [3](/use-cases/ecommerce/part-3-stock-reservation) |
| Two different orders compete for the last unit | The application's conditional `UPDATE` decides. Sinew does not decide stock. | [3](/use-cases/ecommerce/part-3-stock-reservation) |
| Inventory replies after the store has cancelled the order | The saga keeps a record of the cancellation and asks Inventory to release the late reservation. | [4](/use-cases/ecommerce/part-4-fulfilment-recovery) |

The application supplies the stock rules, the ownership checks and any warehouse or payment connection. Sinew supplies the dispatch, the access checks and the messaging mechanisms those rules run through.

### Terms

A **command** asks the system to do something, such as placing an order. A **query** reads a result. An **integration event** records something that happened, such as `OrderPlaced`, so another part of the system can react. A **saga** remembers the stage of a process that spans several steps and decides what to do when a reply arrives or a deadline passes. See the [glossary](/reference/glossary).

### How the application fits together

![Containers of the Aspire shop: three services each with a PostgreSQL database, connected through Azurite queues that carry OrderPlaced, the saga and writer queues, and the stock requests and answers.](/diagrams/09a-aspire-shop-containers.svg)

<DiagramInteractive name="09a-aspire-shop-containers" />

#### Reading the diagram

Boxes are the shopper and operator (outside the system), the three backend services, PostgreSQL, the Azurite queue emulator and the AppHost that starts them. Arrows are calls or messages. Read it from the shopper to the order API, then along the queues. The point to take away: services talk to each other only through queues, and each owns its own database.

| Component | Role | Owner | Data it holds |
|---|---|---|---|
| order-api | Takes orders, publishes `OrderPlaced`, shows order status | Orders | Orders, idempotency receipts, outbox and inbox rows |
| notifications | Hosts the order saga with a receiver of its own, and writes notifications | Order saga | Saga state and timeout, outbox and inbox rows |
| inventory | Reserves and releases stock, holds quarantined messages | Inventory | Products, reservations, quarantine, outbox and inbox rows |
| Azurite | The queue transport for the sample | Platform | Messages in flight |
| AppHost | Starts the services, PostgreSQL and Azurite | Platform | None |

Trust boundaries: the shopper and operator are outside the system. The services hold the queue and database credentials. Out of scope: any real Azure service, which was not tested.

In AspireShop the saga runs inside the notifications process, not inside Orders, and it is hosted with its own receiver. The sample has no payment, shipping or customer account; a product is a SKU and a number.

| Order status | Set by | Meaning in the sample |
|---|---|---|
| `placed` | Orders, when the order commits | The order exists and stock is not yet decided |
| `confirmed` | The saga, on `StockReserved` | The reservation was accepted |
| `cancelled` | The saga, on `out-of-stock` or a timeout | The reason is in `statusReason` |

A store that adds payment and shipping should keep stock, payment and shipment status separate, for example **Stock reserved, payment confirmed, awaiting dispatch**. Sinew has no payment or shipment status. That is application code (see [limits](#limits-and-what-is-not-built)).

## What you will build

| Step | Build | Verify |
|---|---|---|
| 1. Move the checkout route (this page) | Move a MediatR project onto Sinew's dispatcher, then map one native command | The same handler behaviour, then a typed endpoint |
| 2. Protect order access ([part 2](/use-cases/ecommerce/part-2-order-access)) | A named policy, a resource authorizer and a CI manifest check | The owner reads the order. A caller-kind change appears in the manifest check. |
| 3. Reserve stock reliably ([part 3](/use-cases/ecommerce/part-3-stock-reservation)) | An order outbox, an inventory inbox and a conditional stock update | A retried checkout returns the first order. Separate orders compete for the last unit. |
| 4. Recover from a late answer ([part 4](/use-cases/ecommerce/part-4-fulfilment-recovery)) | Saga deadline, compensation and quarantine replay, then a warehouse call that survives a lost reply | A late reservation is released. The warehouse retry creates no second dispatch. |

## Prerequisites

- The .NET 10 SDK and Docker running Linux containers.
- `curl` and `jq` for the shell examples.
- A clone of the Sinew repository: `git clone --branch develop https://github.com/thomas-tran/sinew.git`.
- Optional: [tutorial 1](/introduction/getting-started) for the dispatcher and [reliable order placement](/use-cases/reliable-order-placement) for the outbox and inbox.

## Build it

1. Decide how to start.

   - **An existing MediatR store.** Swap the package so the whole project compiles on Sinew's dispatcher. `Sinew.Compat.MediatR` cannot sit next to MediatR in one project, so this step moves the project, not a single slice. Then move routes to native Sinew interfaces one at a time. The migration sample was built against MediatR 12.5.0. Follow [migrating from MediatR](/use-cases/migrating-from-mediatr) and keep your handler tests.
   - **No existing store.** Run AspireShop, which is already native Sinew.

2. Start AspireShop from the repository root.

   ```sh
   dotnet run --project samples/AspireShop/AspireShop.AppHost --launch-profile http
   ```

   Open the dashboard at `http://localhost:15099` and copy the order API address. The sample starts PostgreSQL and Azurite empty on every run. Its sign-in is a development header (`X-Demo-Claims`), and every protected route answers 401 outside the `Development` environment. A real store authenticates shoppers and staff through its identity provider.

3. Declare the checkout command. The message type carries its access rule. Only a signed-in shopper with the `Orders.Place` policy reaches it over HTTP.

   <<< @/../samples/AspireShop/AspireShop.OrderApi/Orders.cs#place-order-command{csharp}

4. Map the routes. `WithIdempotency(requireKey: true, ...)` makes the `Idempotency-Key` header mandatory and stores the first result for the window.

   <<< @/../samples/AspireShop/AspireShop.OrderApi/OrderApiApp.cs#order-api-routes{csharp}

5. Write the handler so the order row joins the transaction the idempotent route opened. The receipt, the order and the staged `OrderPlaced` commit together or not at all. The relay sends the event after the commit.

   <<< @/../samples/AspireShop/AspireShop.OrderApi/Orders.cs#place-order-handler{csharp}

   The `StoreTransactionAccessor.Current` transaction exists only on a route mapped with `WithIdempotency`. Reaching the handler any other way throws the `InvalidOperationException` shown in the code.

## Design decisions and alternatives

| Decision | Chosen | Alternative | Why |
|---|---|---|---|
| Starting point | One project through the compatibility package, then native routes | Rewrite every handler first | The code keeps compiling at each step. A broker boundary comes later, where a dependency needs independent recovery. |
| Where the event is written | Outbox row in the order transaction | Publish after commit | A crash between commit and publish loses the event. See [ADR M1](/adr/M1-dispatcher-to-outbox). |
| Checkout retries | Idempotency receipt on the route | Client-side retry only | The server returns the stored response and does not run the handler again. See [ADR M5](/adr/M5-scheduling-and-idempotency). |
| Stock availability and reservation | Kept separate | One read, then write | A catalogue query can be an estimate. The conditional update in [part 3](/use-cases/ecommerce/part-3-stock-reservation) is the decision. |
| Checkout decision | A saga | Each service reacts alone | One place holds the order's stage, so late replies are guarded ([part 4](/use-cases/ecommerce/part-4-fulfilment-recovery)). |

## See it in action

Assign the order API address from the dashboard to `ORDERS`. Send the same request twice with the same key.

```sh
curl --fail-with-body -sS "$ORDERS/orders" \
  -H 'Content-Type: application/json' \
  -H 'X-Demo-Claims: sub=alice;scope=orders.write' \
  -H 'Idempotency-Key: espresso-checkout-42' \
  -d '{"sku":"SKU-1","quantity":2,"customerEmail":"alice@example.com","shippingAddress":"1 Main Street"}'
```

Both responses carry the same `orderId`. The second response has the header `Idempotent-Replayed: true`, and nothing is published twice. Read the order as Alice, with the `orderId` from the response:

```sh
curl --fail-with-body -sS "$ORDERS/orders/$ORDER_ID" -H 'X-Demo-Claims: sub=alice;scope=orders.read'
```

The status is `placed`, then `confirmed` once the saga has processed the reply. Reading the same order as another shopper (`sub=bob;scope=orders.read`) returns 404. The [sample README](https://github.com/thomas-tran/sinew/blob/develop/samples/AspireShop/README.md) documents the run and the quarantine scenarios.

| Further check | What to observe |
|---|---|
| Send the request again without `Idempotency-Key` | 400, because the route requires the key |
| Send the same key with a different body | 409, and the handler does not run |
| Run the sample with `--Shop:Saga:OrderTimeout=00:00:25` and order an unknown SKU | After the timeout the order is `cancelled` with the reason `timeout` ([part 4](/use-cases/ecommerce/part-4-fulfilment-recovery)) |

`tests/AspireShop.Tests` covers the retry, the missing key, the quarantine replay and the saga timeout. The 409 for a changed body is covered by the framework tests for [idempotency receipts](/guide/durability/idempotency-receipts), not by the sample. Relay restart and duplicate delivery are covered by the framework's failure tests ([failure behaviour](/guide/operations/failure-behaviour)).

## Limits and what is not built

- AspireShop is a sample: development sign-in, Azurite instead of a real storage account, a random development encryption key, `net10.0` only. See the [Aspire shop guide](/guide/samples/aspire-shop) and its [design page](/guide/samples/aspire-shop-design).
- Delivery is at least once, never exactly once. The inbox protects effects committed in the handler's own transaction. A call to another system needs its own operation key ([part 4](/use-cases/ecommerce/part-4-fulfilment-recovery)).
- Not built in Sinew; application code: a warehouse adapter and its shipment status, payment and refund modules, and the order view that combines stock, payment and shipment status.
- Not built: an MCP server, MCP tool registration, `Sinew.AI` and `Microsoft.Extensions.AI` behaviors. The `Agent` caller kind and the `[Access]` check exist; see [AI agents and MCP tools](/guide/ai). A refund prepared by an assistant and approved by a person is not part of this series; its access rules are in [refunds with an AI assistant](/use-cases/refunds-with-an-ai-assistant).
- Not verified: any real cloud, broker or identity provider.

## Next steps

- [Part 2: Order access](/use-cases/ecommerce/part-2-order-access) adds the ownership check and the CI gate.
- [Reliable order placement](/use-cases/reliable-order-placement), [order fulfilment saga](/use-cases/order-fulfilment-saga) and [migrating from MediatR](/use-cases/migrating-from-mediatr) for the single-topic versions.
