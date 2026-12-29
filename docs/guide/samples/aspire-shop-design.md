---
title: Aspire shop design
description: Architecture, data ownership, message contracts, failure analysis and trade-offs of the Aspire shop sample.
type: concept
area: samples
verified: 5457b84
---

# Aspire shop: design

This page explains how the [Aspire shop sample](/guide/samples/aspire-shop) is built and why. The guide page walks through the code. This page gives the architecture, the data and message contracts, what happens to one order (including when something fails), the Sinew concepts the sample uses, and the choices made along the way. Read it before you copy the sample into a real system.

::: info Status
Every statement here was checked against the code in `samples/AspireShop`, `tests/AspireShop.Tests` and the Sinew sources they use. The sample was run on one Windows machine with Docker Desktop. The end-to-end tests in `tests/AspireShop.Tests` run in one process against PostgreSQL and Azurite containers; they were not rerun for this page. Not done: a cloud run, a real storage account, Azure Service Bus, Key Vault, a Linux run of the AppHost, `net11.0`. The last section lists every limit.
:::

## Goals and non-goals

Goals:

- Show the messaging features of Sinew working together in one system that starts with one command.
- Keep each feature small enough to read in one file, with the file named in this page.
- Be honest about what is a stand-in (sign-in, key, emulator) so nobody mistakes it for production code.
- Run the main scenarios without a person: one delivery, an idempotent retry, quarantine then replay, a saga timeout, retention.

Non-goals:

- A real shop. There is no catalog, payment, shipping or customer account. A product is a SKU and a number.
- Performance. Nothing was measured and the sample says nothing about throughput.
- Ordered processing, fan-out to several consumers, and a dead-letter queue. Storage Queues has none of them.
- A production deployment. There is no infrastructure as code, no real identity provider, no durable key.
- Showing every Sinew feature. Claim check, multi-tenancy, workflows and direct publish are not used.

## System context and containers

Open the [container diagram](/diagrams/09a-aspire-shop-containers.html). It is an interactive page with a light and a dark theme.

Two kinds of people use the system. A **shopper** places and reads orders over HTTP. An **operator** looks at the inventory service's quarantine and replays or discards messages. Everything else is software.

| Container | What it is | What it does |
|---|---|---|
| `order-api` | ASP.NET Core process, project `AspireShop.OrderApi` | Takes `POST /orders` and `GET /orders/{id}`. Writes the order and stages `OrderPlaced` in one transaction. Reads the saga's verdict from the `order-status` queue. Runs its own outbox relay. |
| `inventory` | ASP.NET Core process, `AspireShop.Inventory` | Reserves and releases stock for requests from the `inventory` queue. Exposes the quarantine and stock admin endpoints. |
| `notifications` | ASP.NET Core process, `AspireShop.Notifications` | Runs the order saga on the `orders` queue. Writes notifications in batches from the `notifications` queue. |
| PostgreSQL 17 | One container, three databases | `ordersdb`, `inventorydb`, `notificationsdb`. No data volume. |
| Azurite 3.38.0 | One container, queue service only | The Azure Storage emulator. Four queues with the prefix `shop-`. Nothing is kept on disk. |
| AppHost | `AspireShop.AppHost`, an Aspire host | Starts the two containers and the three projects, waits for each dependency, passes connection strings and the keys, and shows the dashboard. |
| ServiceDefaults | A library, `AspireShop.ServiceDefaults` | OpenTelemetry, the `/health` and `/alive` endpoints, and the development sign-in. Every service calls it. |
| Common | A library, `AspireShop.Common` | The message contracts and `AddShopMessaging`, the one method every service uses to wire Sinew. |

Aspire is Microsoft's orchestration tool for local development. The AppHost is a small program that declares the containers and processes of a system. It is not a deployment tool.

How the AppHost starts things (`AspireShop.AppHost/Program.cs`):

- Each service waits for its database and for the Azurite container (`WaitFor`) and reports health through `/health`.
- Every run makes a new random 256-bit message key and a new random Azurite account key. Both are given to the services as environment variables. Neither is written to a file.
- Four settings given to the AppHost are passed on to the services: the saga timeout, the feedback delay and two retention settings. This is how the README shortens the timeout to seconds.

Each service also repeats the wait inside the process (`ShopInitializer` in `ShopInfrastructure.cs`). A container that is "running" may not accept connections yet, so the service retries PostgreSQL and the storage account for up to two minutes before it gives up.

## Data ownership

Each service owns one database and nothing else reads it. There is no shared table and no cross-service query. The services share a PostgreSQL server for convenience, not data.

| Service | Database and schema | Its own tables | Written by | Read by |
|---|---|---|---|---|
| `order-api` | `ordersdb`, schema `orders` | `orders` (id, customer_id, sku, quantity, status, status_reason, placed_at) | The place-order handler (insert), the status handler (update) | `GET /orders/{id}`, the resource authorizer |
| `inventory` | `inventorydb`, schema `inventory` | `products` (sku, on_hand, never below 0), `reservations` (order_id, sku, quantity) | The reserve and release handlers, the admin `PUT /admin/products/{sku}` | The admin `GET /admin/stock/{sku}` |
| `notifications` | `notificationsdb`, schema `notifications` | `notifications` (order_id, kind, written_at) | The batch writer | `GET /orders/{id}/notifications` |

Every schema also holds the tables Sinew creates when the service starts (`PostgreSqlSchema.EnsureAsync`):

| Sinew table | Holds | Used by |
|---|---|---|
| `outbox` | Messages staged in a transaction and not yet sent, then sent rows until retention deletes them. A scheduled message is a row with a due time. | The relay, and every handler that publishes |
| `inbox` | One row per message handled by one consumer | Duplicate detection |
| `saga` | Saga instances and their completed tombstones | Only `notifications` uses it |
| `receipt` | Idempotency receipts | Only `order-api` uses it |
| `quarantine` | Rejected messages and who resolved them | Consumers that set `QuarantineRejected` |
| `lease`, `recurring`, `schema_version` | Relay shard leases, recurring schedules, the schema version | The host |

Two rules follow from this layout. A service learns about another service's data only through a message. And a message a service sends is written in the same transaction as the data it describes, so a database and its outbox are never out of step.

The tables are created by the service at start with `CREATE TABLE IF NOT EXISTS`. There is no migration tool. See [adapting to production](#adapting-the-sample-to-production).

## Message contracts

The contracts are in `AspireShop.Common/Messages.cs`. Each has a wire name and a version, so the C# type can move or be renamed without breaking a service that has not been redeployed. A **destination** is a logical name. On Storage Queues it becomes a queue named `shop-{destination}`.

| Wire name (version 1) | Destination | Published by | Consumed by | Encrypted |
|---|---|---|---|---|
| `orders.order-placed` | `orders` | `order-api` (place-order handler) | The saga in `notifications` | Yes |
| `inventory.stock-reservation-requested` | `inventory` | The saga | `inventory` (reserve handler) | No |
| `inventory.stock-release-requested` | `inventory` | The saga | `inventory` (release handler) | No |
| `inventory.stock-reserved` | `orders` | `inventory` | The saga | No |
| `inventory.stock-reservation-failed` | `orders` | `inventory` | The saga | No |
| `orders.order-status-changed` | `order-status` | The saga | `order-api` (status handler) | No |
| `notifications.notification-requested` | `notifications` | The saga, now or scheduled | The batch writer in `notifications` | No |
| `SagaTimeout` (registered by `AddSagaTimeouts("orders")`) | `orders` | The saga runtime, to itself | The saga | No |

The queue rule: **one destination, one reading service**. Storage Queues has no topics, so a message cannot reach two services. The sample therefore names each message for what is asked of its one reader (`StockReservationRequested`, not "OrderPlaced to inventory"). When a service needs another service to act, it sends a message of its own. The `orders` queue is the busiest: it carries the order, the two inventory answers and the saga's timeout, all read by the saga.

A message that fails is not a business answer. Out of stock is an answer, so it is the event `StockReservationFailed`. An unknown SKU is a data problem that no retry can fix, so the handler rejects the message and it goes to quarantine.

`NotificationRequested` carries an order ID and a kind, and no address. A real sender would look the address up when it sends. This keeps personal data out of one more table and one more message. `OrderPlaced` is the only message that carries an email and a postal address, which is why it is the only encrypted one.

## One order, step by step

Open the [order sequence diagram](/diagrams/09b-aspire-shop-order-sequence.html) next to this list. A `COMMIT` in the diagram is one PostgreSQL transaction.

1. **The request.** The shopper sends `POST /orders` with a JSON body, an `Idempotency-Key` header, and (in development) `X-Demo-Claims: sub=alice;scope=orders.write`. The development sign-in turns the header into a user with those claims.
2. **Bind and check the key.** The endpoint reads the body and the caller. No authenticated caller means 401 and the request never touches a receipt. A missing, repeated or malformed key means 400 (`requireKey: true`).
3. **Claim the receipt.** The idempotent executor opens a store transaction, makes it the current one, and claims a receipt for the route, the caller and the key. If the same key and the same body committed before, the stored response is returned with `Idempotent-Replayed: true` and nothing below runs. The same key with another body is a 409.
4. **Access and validation.** Inside the dispatch, Sinew checks that the caller is a user (`Callers = CallerKinds.User`) and that the claim `scope=orders.write` is present (`Orders.Place` policy). `PlaceOrderValidator` then checks SKU length, a quantity of 1 to 100, an email with `@`, and an address of up to 500 characters. A failure is a 4xx, nothing is stored, and the key stays free.
5. **The handler.** `PlaceOrderHandler` inserts the order row on the executor's connection and calls `PublishAsync(new OrderPlaced(...))`. Because a transaction is current, `PublishAsync` stages the message in the `outbox` table in that transaction. The payload is encrypted before it is written.
6. **Commit.** The order row, the outbox row and the receipt commit together, or none of them does. The HTTP response is `200` with the new `orderId`. The order's status is `placed`.
7. **The relay.** The outbox relay in `order-api` finds the ready row, sends it to the `shop-orders` queue, and marks the row sent. The relay holds a lease on its outbox shard (30 seconds, renewed each cycle) so two instances never send the same row at once. It polls every 50 ms when it found work and every second when idle.
8. **The saga receives it.** The saga's receiver in `notifications` takes the message from `shop-orders`. The consumer opens a transaction and writes an inbox row for (`order-saga`, message ID). A second delivery of the same message finds the row and is acknowledged without running the handler.
9. **The saga starts.** `OrderSaga.Handle(OrderPlaced)` sets the stage to `Placed` and records a `Send(StockReservationRequested)`. The runtime saves the saga state and stages the request and a `SagaTimeout` due after the timeout (15 minutes by default) in the same transaction. A handler does no I/O, so running it again after a version conflict has no side effect.
10. **The request travels.** The relay in `notifications` sends `StockReservationRequested` to `shop-inventory`.
11. **Inventory reserves.** `ReserveStockHandler` runs inside the transaction that holds the inbox row. One statement takes the stock (`on_hand = on_hand - n WHERE on_hand >= n`), so two orders cannot take the last unit. It then inserts the reservation and stages `StockReserved`. Inbox row, stock change, reservation and event commit together.
12. **The answer travels.** The relay in `inventory` sends `StockReserved` to `shop-orders`.
13. **The saga confirms.** The saga is still `Placed`, so it moves to `Confirmed`, stages `OrderStatusChanged(confirmed)` and `NotificationRequested(order-confirmed)`, schedules `NotificationRequested(feedback-request)` for the feedback delay (3 days), and completes. Completing cancels the pending timeout and keeps the instance as a tombstone for 14 days (the inbox window).
14. **The status returns.** The relay sends `OrderStatusChanged` to `shop-order-status`. `order-api` handles it in an inbox transaction with `UPDATE ... WHERE status = 'placed'`, so a late or repeated message cannot change a final status.
15. **The notification.** `NotificationRequested` goes to `shop-notifications`. The batch writer collects up to 50 messages, or what arrived within one second of the first, and writes them with one `INSERT ... unnest(...)` in the batch's transaction, together with the inbox row of every message.
16. **The shopper reads the result.** `GET /orders/{id}` needs `scope=orders.read`. A resource authorizer then compares the order's owner with the caller. An order of someone else answers 404, the same as an order that does not exist.

### What happens when something goes wrong

The [failure paths diagram](/diagrams/09c-aspire-shop-failure-paths.html) shows the quarantine, replay and timeout branches. The table covers every point on the main path.

| Failure | What happens | What keeps it correct | Tested in the sample |
|---|---|---|---|
| Request fails validation or access | 4xx. The transaction rolls back and the receipt is not stored. The key can be used again. | Receipt, order and outbox row share one transaction. | The test for a missing key and for no credentials |
| Client retries after a lost response | The stored response is returned. No second order, no second outbox row. | The receipt commits with the order. | Yes (same key twice returns the same order) |
| Process crashes after the commit, before the relay sends | The outbox row is still ready. After the lease expires, this instance after restart (or another one) sends it. | The row is durable in the same transaction as the order. | No. The sample has no crash test. |
| Relay sends, then crashes before marking the row sent | The row is sent again with the same message ID. | The receiver's inbox drops the second copy. | No |
| The queue delivers a message twice, or two receivers race | The second delivery finds the inbox row and is acknowledged. Handler effects happen once. | Inbox row written in the handler's transaction. A concurrent duplicate waits for the first. | The test checks that the stock moved once, but it does not force a duplicate |
| A handler throws (for example the database is down) | The transaction rolls back. The failure policy retries after 1, 2, 4 and 8 seconds. On the fifth failed delivery the message is rejected as `RetriesExhausted`. | Rollback undoes the stock change and the staged event. | No |
| The SKU is unknown | The handler throws `RejectMessageException("unknown-sku")`. No retry. The consumer writes a quarantine record in its own transaction, then the queue deletes the message. | The record is written before the delete. If the write fails, the message is not rejected and comes back. | Yes |
| Operator replays | `QuarantineService.ReplayAsync` runs the stored message through the same consumer, with the inbox and the handler. On success the record is `Replayed` and the actor is stored. | Replay is at least once. A crash between the handler's commit and the record update leaves the record active. A second replay finds the inbox row and does not run the handler again. | Yes, before the timeout |
| No answer by the saga timeout | The `SagaTimeout` message arrives. The saga is still `Placed`, so it cancels (reason `timeout`), publishes the verdict and the cancelled notification, and sends `StockReleaseRequested`. The order shows `cancelled`. | Each step is a handler decision on saved state. A timeout that arrives after the order was decided is ignored. | Yes |
| The reservation arrives after the cancel (a late replay) | The saga is a tombstone with stage `Cancelled`. It sends `StockReleaseRequested`, so the stock is given back. | The tombstone is kept for 14 days, the same as the inbox window. Release deletes the reservation and returns the stock in one statement, so it is safe twice and safe for an order with no reservation. | No |
| The reservation arrives after the tombstone was purged | The saga's not-found handler sends the release. | `NotFound<StockReserved>` in the saga definition. The message is first retried for a while in case the instance does not exist yet. | No |
| The saga receiver stops | The `order-saga` health check turns unhealthy. | See the [limits](#limits): nothing restarts it. | No |

The saga's own timeout message is cancelled when the saga completes. If the relay had already claimed the row, the generation check on the timeout discards it (`sinew.saga.timeout.stale`).

### The order sequence

![Sequence of one order: the shopper posts, the outbox relays OrderPlaced, the saga requests stock, inventory reserves, the saga confirms and notifications are written in a batch](/diagrams/09b-aspire-shop-order-sequence.svg)

<DiagramInteractive name="09b-aspire-shop-order-sequence" />

#### Reading the diagram

Participants run left to right across the top and time runs downward. Each arrow is an HTTP call or a message; a note such as "COMMIT" marks a database transaction. The point to take away: every state change and the message that announces it commit together, and each hop between services is delivered at least once through a relay.

The numbered list in "One order, step by step" above follows the arrows in order. Where a step says COMMIT, that step is atomic. A crash after a COMMIT and before the relay sends is safe, because the outbox row is committed and a later relay sends it. A failure between a send and its mark causes a duplicate, which the receiving inbox removes. See [failure behaviour](/guide/operations/failure-behaviour).

### Failure paths

![Failure paths of the sample: an unreachable stock handler leads to quarantine and operator replay, and a saga timeout leads to cancel and release](/diagrams/09c-aspire-shop-failure-paths.svg)

<DiagramInteractive name="09c-aspire-shop-failure-paths" />

#### Reading the diagram

Lanes group the steps by service. The main path runs top to bottom; the branches show the saga timeout, the rejected reserve request that lands in quarantine, and the operator listing, fixing and replaying it. The point to take away: a message that cannot succeed is parked with a reason instead of being lost, and an operator action rejoins the normal path.

| Failure | Detection | Recovery |
|---|---|---|
| Reserve handler rejects a request | Rejected message written to quarantine | Operator lists the record, fixes the data and replays it |
| Stock never answers | The saga timeout fires | The saga cancels and the release handler returns stock |

## Concepts

Each concept below says what it is, how the sample uses it, and where to read the code.

### Outbox

A service that changes its database and then sends a message can crash between the two. The message is lost, or sent for a change that did not commit. The **transactional outbox** fixes this: the message is written to a table in the same transaction as the change. A separate process, the **relay**, reads committed rows and sends them. If the transaction rolls back, there is no row, so nothing is sent.

In the sample, `PlaceOrderHandler` calls `PublishAsync` while the idempotent route's transaction is current, so the event is staged, not sent. Every service runs a relay through `messaging.UseHost()`. The relay sends at least once. Read `OrderApi/Orders.cs` (`place-order-handler`) and `Common/ShopInfrastructure.cs` (`add-shop-messaging`). Background: [outbox and relay](/guide/messaging/outbox-and-relay).

### Inbox and duplicate detection

The **inbox** is the receiving side of the same idea. Before a handler runs, the consumer writes the message ID and the consumer name to an `inbox` table inside the handler's transaction. If the row already exists, the message was handled, and the delivery is acknowledged without running the handler. Because the row and the handler's writes commit together, a crash cannot leave one without the other.

Handlers in the sample (`ReserveStockHandler`, `OrderStatusChangedHandler`, `NotificationWriter`) write through `StoreTransactionAccessor.Current` or `MessageBatch.Transaction` so their changes join that transaction. A message is handled once per consumer name, so two consumers of one queue would each run it. Read `Inventory/Stock.cs`. Background: [consumer and inbox](/guide/messaging/consumer-and-inbox).

### At least once, and effectively once

A queue cannot promise exactly one delivery. Storage Queues delivers at least once: a message whose handler did not finish becomes visible again when its lease (30 seconds by default) lapses, and the relay may resend a row. So a handler may be called more than once for the same message.

The sample aims for **effectively once**: the effect on the database happens once even if the message arrives twice. The inbox gives that, inside the retention window of the inbox (14 days here). A duplicate that arrives after the inbox row was deleted runs the handler again. Effects outside the database are not covered: the sample has none, because the "notification" is a row, not a sent email. A real sender needs its own idempotency, for example `ConsumeContext.IdempotencyKey`, which is stable across redeliveries.

### Idempotency keys

An **idempotency key** is a value the client chooses for one attempt and sends again on every retry, so the server can tell a retry from a new request. It is a different thing from a message ID: the key protects the HTTP call, the message ID protects the queue.

`WithIdempotency(requireKey: true, window: 48h)` on the route does this. A receipt records the route, the caller, the key, a hash of the request and the response. The hash is computed from the bound message, so spacing and property order in a retry do not matter. Rules: same key and body returns the stored response; same key and another body is 409; a key still being processed waits, then 409; failures are not stored. The 48-hour window is longer than a shopper app keeps retrying one attempt. The receipt is private to one caller on one route. Read `OrderApi/OrderApiApp.cs` (`order-api-routes`). Background: [idempotency receipts](/guide/durability/idempotency-receipts).

### Quarantine and replay

Storage Queues has no dead-letter queue. When a consumer rejects a message, the queue deletes it. Setting `QuarantineRejected = true` on a subscription makes the consumer write the rejected message, with its reason, to a `quarantine` table in the service's own database first. The record keeps the envelope and the payload (still encrypted for an encrypted contract).

An operator then lists the records, fixes the cause, and replays. In the sample the inventory service maps Sinew's own operator endpoints with `MapSinewQuarantine`, under `/admin/quarantine` and protected by the policy `Inventory.Admin` (claim `role=inventory-admin`). The same operations are available from a terminal as `sinew quarantine`. Against the sample, set `SINEW_TOKEN` to the claims text (`sub=ops;role=inventory-admin`; the development sign-in accepts it as a bearer token) and pass `--url http://localhost:<port>/admin/quarantine`:

| Endpoint | Does |
|---|---|
| `GET /admin/quarantine` | Lists records, oldest first, active ones unless `?status=` says otherwise (`replayed`, `discarded`, `all`), without the payload |
| `GET /admin/quarantine/{id}` | Reads one record |
| `POST /admin/quarantine/{id}/replay` | Replays and returns the outcome: `Handled`, `StillFailing`, `NotFound`, `NotActive`, `UnknownConsumer` or `Unreadable`. A service that parks [outbox rows](/guide/durability/quarantine#outbox-rows) can also answer `Released` or `AlreadyInOutbox` |
| `POST /admin/quarantine/{id}/discard` | Gives the message up, with a note. The record is kept as `Discarded` |

The endpoints require the policy, and the `sub` claim of the caller is recorded as the actor; a caller without one cannot replay or discard. Replay restarts the delivery count at 1. Read `Inventory/InventoryApp.cs` (`quarantine-admin`, one line) and the `unknown-sku` branch in `Inventory/Stock.cs`. Background: [quarantine](/guide/durability/quarantine) (the endpoints and the `sinew` tool are built).

### Saga with a timeout

A **saga** coordinates a process that spans services. It keeps a small state, reacts to messages, sends new ones, and compensates when something fails. `OrderSaga` has three stages (`Placed`, `Confirmed`, `Cancelled`) and four handlers: `OrderPlaced` starts it, `StockReserved` and `StockReservationFailed` move it, and the timeout cancels it.

Three rules shape the code. Handlers are synchronous and do no I/O: `Send`, `Publish`, `Schedule` and `Complete` only record what to do, and the runtime applies the effects in the transaction that saves the state. Every handler checks the stage first, because replies arrive in any order and late. And a completed saga stays as a tombstone (14 days here, the inbox window), so a late message still finds something to talk to.

The **timeout** is a message the saga schedules to itself when it starts (`Timeout = settings.Timeout`). It is stored in the outbox with a due time and sent when due. Completing the saga cancels it. The compensation on timeout is the release request: the reservation may still be in the inventory queue or in quarantine, so asking for a release makes the outcome right either way. Read `Notifications/OrderSaga.cs`. Background: [lightweight sagas](/guide/messaging/lightweight-sagas) and [scheduling](/guide/messaging/scheduling).

### Batching

A **batch handler** receives many messages in one call. The notification writer does one `INSERT` for up to 50 messages. A batch closes at 50 messages or one second after its first message, whichever comes first, so the batch adds at most about a second of delay. The batch's transaction holds the inbox rows of all its messages and the write. If the write fails, the batch rolls back and each message is run alone (`IsolateFailures`), so one bad row does not hold back the rest. Rejected messages from the batch consumer are quarantined too. Read `Notifications/NotificationWriter.cs`. Background: [batch processing](/guide/messaging/batch-processing).

### Encryption at rest and the key provider

`AddContract(..., encrypt: true)` encrypts the payload with AES-256-GCM before it is written to the outbox. It stays ciphertext in the queue and in the receiver's inbox and quarantine rows. Headers (message ID, contract name, time, correlation ID) stay readable. Both sides that handle `OrderPlaced` register it with `encrypt: true`, and a receiver that expects an encrypted contract refuses a plaintext message.

A **key provider** turns a key ID into a 256-bit key. The sample uses `ConfigurationMessageKeyProvider`: it reads `Sinew:Encryption:CurrentKeyId` and `Sinew:Encryption:Keys:{id}` from configuration. The AppHost makes one random key per run and gives the same one to every service. If `Shop:KeyVault:KeyId` is set, the code uses `UseKeyVaultKeyProvider` instead, which was never run against a real vault. Read `Common/ShopInfrastructure.cs` (`message-keys`). Background: [encryption](/guide/security/encryption), [Key Vault](/guide/security/key-vault).

### Retention

Without a retention policy Sinew keeps every outbox, inbox and quarantine row for ever. `UseRetention` starts a loop that deletes old rows in bounded batches. The sample sets:

| Kind | Sample default | Why |
|---|---|---|
| Sent outbox rows | 7 days | They are history only. Unsent rows are never deleted. |
| Inbox rows | 14 days | The window in which a duplicate is still recognised. It must outlast the longest redelivery (the minimum Sinew accepts is 1 hour). |
| Resolved quarantine records | 90 days | The record holds who resolved it. Active records are never deleted. |
| Loop interval | 5 minutes | |

Expired idempotency receipts are deleted too (a Sinew default). Saga tombstones are purged by the host's maintenance loop, 14 days after completion (the same setting as the inbox). The end-to-end test shortens sent-outbox retention to 5 seconds and checks that sent rows disappear. Read `Common/ShopInfrastructure.cs` (`retention-settings`). Background: [retention](/guide/messaging/retention).

### Access policy and caller kinds

Every Sinew route has an access level. A message with no `[Access]` attribute is **internal**: only code in the same process can send it, and no HTTP or message adapter can reach it. `PlaceOrder` and `GetOrder` carry `[Access(Policy = ..., Callers = CallerKinds.User)]`, so only a signed-in user reaches them over HTTP, and only with the policy's claim.

The caller kind matters on the message side too. Event handlers run for a delivery as a **workload** caller named `consumer:{subscription}`, not as the user who started the order. The user in the envelope is for audit only. `OwnOrdersOnly` is a **resource authorizer**: it runs after the policy and validation and decides about one object, answering `NotFound` so the API does not reveal that another customer's order exists. The quarantine endpoints use plain ASP.NET Core authorization, not a Sinew access attribute. Read `OrderApi/Orders.cs`. Background: [access](/guide/security/access).

### Health checks and telemetry

`AddShopMessaging` registers three Sinew health checks: `outbox-relay`, `message-store` and `receivers`. The notifications service adds `order-saga`. `ServiceDefaults` adds a `self` check tagged `live`. `/health` runs all checks (readiness). `/alive` runs only the `live` ones. Both are mapped in `Development` only.

| Check | Unhealthy when | Degraded when |
|---|---|---|
| `outbox-relay` | No cycle finished yet, recent cycles failed, or none finished within the lease time (30 s) | A shard is backing off after a failed send |
| `message-store` | A transaction cannot be opened | |
| `receivers` | A receiver died and is waiting to be replaced | |
| `order-saga` | The saga receiver has not started, or its delivery loop stopped | |

A relay that holds no lease because another instance holds them is healthy (standby). For telemetry, `AddServiceDefaults` subscribes to the `Sinew` meter and activity source (and Npgsql's), and exports through OTLP when the AppHost has set `OTEL_EXPORTER_OTLP_ENDPOINT`. Health probes are filtered out of traces, and a sampler drops client spans that have no parent: the relay and the receivers poll PostgreSQL and the queue every second, and without the sampler those polls were about 650 one-span traces a minute that pushed an order's trace out of the dashboard within a minute. One order is one trace: `POST /orders` in `order-api`, then the `process` spans of the saga in `notifications` and of `inventory`, with their PostgreSQL and queue spans below them. The relay's `send` spans are traces of their own, one per hop. `AspireShop.Tests` checks that the `dispatch` and `process` spans of an order share one trace id. Only the dashboard's traces page was inspected (2026-12-10); its metrics and logs pages were not. Read `ServiceDefaults/ServiceDefaultsExtensions.cs`. Background: [telemetry](/guide/messaging/telemetry), [metrics reference](/reference/metrics).

## Decisions and trade-offs

These follow the style of the repository's ADRs: context, decision, alternatives, consequences. They are decisions of the sample, not of the framework. The README and the project files record the reasons for D2, D3, D6 and D7. Nothing written down records the reasons for D1, D4 and D5, so those are marked **inferred**: they are the trade-offs a reader should weigh, not statements by the author.

### D1. Three services, with these boundaries (reasons inferred)

**Context.** The sample must show an outbox, a consumer with quarantine, and a saga, with messages crossing processes.

**Decision.** Split by who owns the data and the feature: `order-api` owns orders and the HTTP edge, `inventory` owns stock and the poison-message story, `notifications` owns the saga and the batch writer.

**Alternatives.** One service with in-process messaging would hide the transport, the relay and the duplicates. Five or six services (separate saga, separate notification) would add processes and no new concept. A saga inside `order-api` would be closer to ownership of the order, but then the order API would send `OrderPlaced` to itself.

**Consequences.** The saga lives in `notifications`, which is not the natural owner of an order. It is there so that the saga's queue and the order's queue are different, which is what makes every hop visible. A real shop would likely put the saga with orders.

### D2. Storage Queues and Azurite, not Service Bus

**Context.** The sample must run from a repository clone with Docker, using only open-source licences.

**Decision.** Use Azure Storage Queues against Azurite. Show the Service Bus registration as compiled configuration only (`samples/DocSamples/ServiceBus.cs`).

**Alternatives.** The Service Bus emulator would give topics, sessions and a dead-letter queue, but its image licence is not open source, so this repository neither pulls nor references it. Sinew has no RabbitMQ or Kafka adapter yet, so those containers are not an option. The in-memory transport needs no containers but shows nothing about a real broker.

**Consequences.** There are no topics, so each message has one reading service and the contracts are named for the request. There is no ordering and no dead-letter queue, so the sample quarantines. A queue's real throttling and limits are not exercised because Azurite is an emulator. Moving to Service Bus changes the registration in one method, but the topology (topics, subscriptions) would then be a design task.

### D3. Ordered processing is not shown

**Context.** A shop often needs messages for one order or one customer handled in sequence.

**Decision.** Do not show it. The Storage Queues adapter refuses an ordered subscription at start.

**Alternatives.** Faking order with `MaxInFlight = 1` would serialise everything and still not guarantee order across receivers. Ordered processing needs a broker with per-key order, such as Service Bus sessions.

**Consequences.** The sample's handlers are written so that order does not matter: the saga guards every handler on its stage, the status update only moves out of `placed`, and release is safe twice. That is also a useful property in a system that has ordering. See [ordered processing](/guide/messaging/ordered-processing).

### D4. In-process end-to-end tests, not the Aspire testing package (reasons inferred)

**Context.** The scenarios must run without a person, in CI.

**Decision.** `ShopFixture` starts PostgreSQL and Azurite with Testcontainers (pinned images), builds the three services with `InventoryApp.Build`, `NotificationsApp.Build` and `OrderApiApp.Build` in the test process on loopback ports chosen by the system, and passes settings as command-line arguments. The test shortens the saga timeout to 20 seconds and sent-outbox retention to 5 seconds. Without a working Docker daemon the tests are skipped with the reason.

**Alternatives.** `Aspire.Hosting.Testing` would run the real AppHost and so test the wiring in `Program.cs`. Against it: one more package, a slower start, and the AppHost is not what the sample is about. For it: it would test the wiring in `Program.cs`. Mocks would skip the transport and the database, where the failures are.

**Consequences.** The AppHost is not covered by any automated test. It was run by hand once. The tests start all services in one process, so they cannot show a crash of one service. A test can wait for a status, but it cannot force a duplicate delivery.

### D5. A header-based development sign-in (reasons inferred)

**Context.** The sample has access policies and must be tried with `curl`. A real identity provider would need an account and secrets.

**Decision.** `X-Demo-Claims` (`sub=alice;scope=orders.write`) is accepted only when the environment is `Development`. In any other environment no authentication scheme exists, so every protected route answers 401.

**Alternatives.** A local identity server container adds weight and a licence question. A fixed bearer token is a secret in the repository. No authentication would make the policies meaningless.

**Consequences.** Anyone who can reach a Development instance can claim anything. The sample fails closed outside Development. It is a stand-in and the first thing to replace.

### D6. The saga has its own consumer

**Context.** The consumer host builds receivers from `Subscribe` and `SubscribeBatch`. In `1.0.0`, which the sample uses, it does not subscribe sagas. `SubscribeSagas` was added later and closes the three gaps below.

**Decision.** `OrderSagaService` is a hosted service that builds a `MessageConsumer`, registers the saga through `SagaHost`, creates a receiver on `orders`, and reports its own health.

**Alternatives.** Wait for host support for sagas. Or run the saga's handlers through a plain `Subscribe` consumer, which is not how sagas are registered today.

**Consequences.** Three gaps follow, and each is a limit of the sample. `QuarantineService` cannot replay the saga's rejected messages, because it only knows consumers made by `Subscribe`; they can be listed and discarded. The host's receiver supervision does not restart the saga's receiver. And the host's `receivers` health check does not see it, which is why `order-saga` is a separate check. The wiring is the code the host would run, so it is a useful reference for the day the host does it.

### D7. One AppHost project file with a per-platform lock file

**Context.** The sample projects use lock files so a diff shows every new package.

**Decision.** The AppHost is restored without locked mode (`RestoreLockedMode=false`). Every other project stays locked.

**Alternatives.** Lock the AppHost anyway, and fail a locked restore on Linux with NU1004. Or use Aspire 17, which needs the Aspire CLI bundle (several hundred MB) and marks the AppHost SDK obsolete.

**Consequences.** The Aspire 13 SDK takes the dashboard and the orchestrator from two NuGet packages chosen by the operating system, so the lock file records `win-x64`. Other package versions are still pinned by `Directory.Packages.props`. The warning ASPIRE010 is suppressed for the same reason. A Linux restore of the AppHost was not run.

## Adapting the sample to production

Replace these. Each is a place where the sample is knowingly weak.

| Area | In the sample | Replace with |
|---|---|---|
| Key provider | A random key per run, from an environment variable | Key Vault (`Shop:KeyVault:KeyId` selects `UseKeyVaultKeyProvider`, never run against a real vault) or your own `IMessageKeyProvider`. Keep old keys so old messages stay readable. |
| Sign-in | `X-Demo-Claims` header | Token validation from your identity provider in `AddDevelopmentSignIn`'s place. Keep the policies and claim names, or change both together. |
| Transport | Storage Queues on Azurite | A real storage account, or Service Bus if you need topics, ordering or dead-lettering. Revisit the contracts: with topics, events can fan out. |
| Topology | One reading service per queue | Topics and subscriptions if more than one service needs an event. |
| Schema | `CREATE TABLE IF NOT EXISTS` at start, with seed rows in the inventory | A migration tool run by your pipeline. Sinew's own tables carry a `schema_version` table; plan for upgrades. |
| Secrets | Connection strings and keys as plain environment variables | A secret store. The Aspire dashboard can show the environment variables of a resource, and the sample passes both keys as plain values, so treat them as visible to anyone who opens the dashboard. |
| Health endpoints | `/health` and `/alive` mapped in Development only | Map them in every environment, and decide who may call them. |
| Retention | Windows in days | Windows you have chosen: the inbox window must outlast the longest redelivery you accept. |
| The saga | Hosted by the sample | Host support, when it exists, or keep the service and add your own restart. |
| Data in `OrderPlaced` | Carries an email and an address the saga never uses | Send only what the consumer needs, or an ID the consumer resolves. |
| Tests | Containers, in one process | Add a test of the real topology and a crash test of the relay. |

Also decide what the sample leaves open: who is allowed to replay a quarantined message, how long an operator has before the saga timeout, and what a customer sees while an order is `placed`.

## Operations

What to watch, using what the sample already exposes. Metric names are on the `Sinew` meter. Counters become `_total` and times become `_seconds` in Prometheus.

| Signal | Why | Suggested alert |
|---|---|---|
| `sinew.outbox.oldest_age`, `sinew.outbox.backlog` | The oldest unsent message and the number waiting. The first sign that a relay or the queue is stuck. Several instances report the same value, so take the maximum. | Oldest age above a few lease times (one minute here), for a few minutes |
| `sinew.relay.cycle.age` and the `outbox-relay` check | A stalled relay | Age above the lease time (30 s) |
| `sinew.relay.shards.backing_off`, `sinew.relay.lease.lost` | The relay cannot send, or lost a lease | Any value that stays above 0 |
| `sinew.quarantine.added` (by reason) | Messages need an operator. Growth is an incident, not a size problem. | Any increase, routed to the operator who can replay; page when a reason such as `RetriesExhausted` spikes |
| `sinew.quarantine.resolved` | Whether quarantine is being worked | Added minus resolved stays positive for longer than the saga timeout |
| `sinew.consumer.backlog` (Storage Queues, approximate), `sinew.consumer.in_flight` | A queue that grows, or handlers that are stuck | Backlog rising while in-flight is at `MaxInFlight` |
| `sinew.consumer.handled` (by outcome) | Retries, rejects and duplicates by consumer | A rising reject or retry share |
| `sinew.duplicates` (by layer) | How often duplicates arrive. A sudden rise means redelivery storms or lease problems. | Rate well above the normal baseline |
| `sinew.saga.timeouts`, `sinew.saga.timeout.stale`, `sinew.saga.late_messages`, `sinew.saga.not_found`, `sinew.saga.conflicts` | Timeouts are cancelled orders. Late messages and not-found messages mean compensation ran. | Timeouts per hour above normal; any `not_found` |
| `sinew.batch.size`, `sinew.batch.wait`, `sinew.batch.isolations` | Batch behaviour. Isolations mean a batch failed and ran message by message. | Isolations above 0 for long |
| `sinew.retention.deleted`, `sinew.retention.failures` | Retention is working | Failures above 0 for several intervals, or table size growing |
| `sinew.receiver.restarts` | A receiver died and was replaced (not the saga's) | Repeated restarts of one consumer |
| `/health` checks `outbox-relay`, `message-store`, `receivers`, `order-saga` | Readiness | Any `Unhealthy`; the AppHost already shows it per resource |

Two operational facts. The saga receiver is not restarted if it dies, so treat an unhealthy `order-saga` as a reason to restart the `notifications` process. And a quarantined message is only useful while an operator can replay it: after the saga timeout the order is already cancelled, and a replay then reserves stock that the saga releases again.

## Limits

What was done:

- The AppHost was started on one Windows 11 machine with Docker Desktop, and an order was placed, confirmed, quarantined, replayed and cancelled by timeout through the real HTTP endpoints. This is the manual run recorded on the guide page and in the stage notes; it was not repeated for this page.
- The end-to-end tests in `tests/AspireShop.Tests` cover a confirmed order with one reservation and a notification, an idempotent retry, refusal of a missing key and of anonymous calls, quarantine then replay, a saga timeout, retention of sent outbox rows, and the `sinew quarantine` tool against the running inventory service. They were not rerun for this page. The quarantine and timeout scenarios run with a 20-second timeout.
- Every statement on this page was read against the code. The behaviour of the Sinew components comes from their own tests, not from this sample.

What was not done:

- No crash test. Crash after commit, a lost relay acknowledgement, and a forced duplicate delivery are described from the design and the Sinew tests, not shown by this sample.
- No cloud run, no real storage account, no Service Bus, no Key Vault. Azurite does not exercise throttling or limits (a message is limited to 48 KiB of headers and payload on Storage Queues).
- The AppHost has no automated test. A Linux run and a locked restore of the AppHost were not done.
- The dashboard's metrics and logs pages were not inspected, and no alert listed above was set up. The traces page was inspected once, by hand, on 2026-12-10.
- The skip path of the tests without Docker was not run.
- `net10.0` only. The sample references the released `1.1.0-rc.1` Sinew packages, not the source projects. It was not built for `net11.0`, and it is not trimmed or published with Native AOT.
- Sample limits that are by design: the saga receiver is not supervised, `QuarantineService` cannot replay saga messages, and the saga tombstone and the inbox window share one setting (`Shop:Retention:Inbox`, 14 days), because Sinew advises a tombstone at least as long as the dedupe window. `OrderSagaSettings.From` reads it for the saga. Once both are purged, the not-found handler covers a late `StockReserved`, not every message.
- No performance data of any kind.

## Related

- [Aspire shop sample](/guide/samples/aspire-shop): the code, region by region
- [Outbox and relay](/guide/messaging/outbox-and-relay), [consumer and inbox](/guide/messaging/consumer-and-inbox), [consumer host](/guide/messaging/consumer-host)
- [Idempotency receipts](/guide/durability/idempotency-receipts), [quarantine](/guide/durability/quarantine), [lightweight sagas](/guide/messaging/lightweight-sagas)
- [Azure Storage Queues](/guide/transports/azure-storage-queues), [Azure Service Bus](/guide/transports/azure-service-bus)
- [Encryption](/guide/security/encryption), [retention](/guide/messaging/retention), [telemetry](/guide/messaging/telemetry)
