---
title: Aspire shop sample
description: Run a three-service shop with Aspire, PostgreSQL and Azurite to see outbox, inbox, saga, quarantine and batching working together.
type: guide
area: samples
verified: 5457b84
---

# Aspire shop sample

`samples/AspireShop` is a small shop made of three services, run by a .NET Aspire AppHost. It puts the messaging features of Sinew into one system you can start with a single command: an order API, an inventory consumer, and a notification service that runs an order saga with a timeout.

::: info Status
Built, and run on one Windows machine with Docker Desktop: the AppHost started, and an order was placed, confirmed, quarantined, replayed and cancelled by timeout through the real HTTP endpoints. The same scenarios run headless in `tests/AspireShop.Tests` against PostgreSQL and Azurite containers. The projects use the released `1.1.0-rc.2` packages from nuget.org, not the Sinew source. That run, by hand and headless, was made with `1.0.0-rc.1.3`; the moves to `rc.2`, `rc.3` and `1.0.0` were checked by a locked-mode restore and build, and the headless tests run in CI. The headless tests also passed by hand on `1.1.0-rc.1` and `1.1.0-rc.2`. Not done: a run in any cloud, a run against a real storage account or Azure Service Bus, a Linux run of the AppHost, and Key Vault (configuration only, never run). The sample is `net10.0` only. Read [what the sample does not show](#what-the-sample-does-not-show) before copying it.
:::

The architecture, the data and message contracts, the failure analysis and the reasons behind the choices are on the [design page](/guide/samples/aspire-shop-design).

## The system

| Service | Role | Sinew features it shows |
|---|---|---|
| `order-api` | Takes `POST /orders`, reads `GET /orders/{id}` | Access policies and caller identity, a resource authorizer, an idempotent POST, the transactional outbox, encrypted bodies, a subscriber for status changes |
| `inventory` | Reserves stock for each order | A consumer with retry, rejection into quarantine, and the quarantine and replay endpoints |
| `notifications` | Runs the order saga and writes notifications | A saga with a timeout and retention, scheduled messages, a batch handler |

All three share a PostgreSQL server (one database each) and one Azurite storage account. Azurite is the Microsoft Azure Storage emulator; the queues speak the Storage Queues protocol.

```text
POST /orders -> orders.outbox -> queue "orders"  -> saga -> queue "inventory" -> reserve stock
                                                    ^                               |
                                                    +---- StockReserved / Failed ---+
saga -> queue "order-status" -> order-api updates the order      saga -> queue "notifications" -> batch writer
```

## Containers and services

![Containers of the Aspire shop: three services, one PostgreSQL server with a database each, and one Azurite storage account](/diagrams/09a-aspire-shop-containers.svg)

<DiagramInteractive name="09a-aspire-shop-containers" />

### Reading the diagram

Boxes are processes or containers, grouped by boundary. Arrows are calls or messages and carry labels. Read from the services on the left to the shared infrastructure on the right. The point to take away: each service owns its own database, and the services talk to each other only through Storage Queues.

| Component | Role | Owner | Data it holds |
|---|---|---|---|
| `order-api`, `inventory`, `notifications` | The three services | One team each (sample) | Their own database only |
| PostgreSQL server | One database per service | Shared host, separate databases | Outbox, inbox, saga and business tables |
| Azurite | Storage Queues emulator | Shared | Messages in flight |

Trust boundary: the services and the infrastructure run on one machine under the AppHost. Out of scope: real Azure, authentication providers other than the sample test setup.

## The AppHost

The AppHost starts PostgreSQL and Azurite as containers, then the three projects as processes, and gives each its connection strings.

<<< @/../samples/AspireShop/AspireShop.AppHost/Program.cs#apphost-infrastructure{csharp}

<<< @/../samples/AspireShop/AspireShop.AppHost/Program.cs#apphost-services{csharp}

Azurite is not a built-in Aspire resource in the version used here, so the sample declares it:

<<< @/../samples/AspireShop/AspireShop.AppHost/AzuriteResource.cs#add-azurite{csharp}

## Messaging setup shared by the services

Every service calls one method. It reads the connection strings, creates the schema and tables before anything starts, and registers PostgreSQL, Storage Queues, the key provider, the host and retention.

<<< @/../samples/AspireShop/AspireShop.Common/ShopInfrastructure.cs#add-shop-messaging{csharp}

Encryption keys come from configuration. The AppHost generates a random key for every run, so no key is written to a file:

<<< @/../samples/AspireShop/AspireShop.Common/ShopInfrastructure.cs#message-keys{csharp}

Retention is set from configuration too. The sample uses days for the inbox and sent outbox rows, because the inbox window must outlast the longest redelivery:

<<< @/../samples/AspireShop/AspireShop.Common/ShopInfrastructure.cs#retention-settings{csharp}

## The order API

The contract is encrypted, because it holds an email address and a shipping address:

<<< @/../samples/AspireShop/AspireShop.Common/Messages.cs#order-placed-contract{csharp}

The command carries its access rule. Only a user with the policy can place an order:

<<< @/../samples/AspireShop/AspireShop.OrderApi/Orders.cs#place-order-command{csharp}

The handler writes the order and publishes the event in the same PostgreSQL transaction. If the transaction rolls back, nothing is published:

<<< @/../samples/AspireShop/AspireShop.OrderApi/Orders.cs#place-order-handler{csharp}

A user reads only their own orders. Another user's order is reported as not found, so the API does not reveal that it exists:

<<< @/../samples/AspireShop/AspireShop.OrderApi/Orders.cs#own-orders-only{csharp}

The routes, the idempotency window and the messaging contracts:

<<< @/../samples/AspireShop/AspireShop.OrderApi/OrderApiApp.cs#order-api-routes{csharp}

<<< @/../samples/AspireShop/AspireShop.OrderApi/OrderApiApp.cs#order-api-messaging{csharp}

A second `POST` with the same `Idempotency-Key` returns the first order and publishes nothing. A request with no key is refused with 400.

## Inventory, quarantine and replay

The reservation is one conditional update, so two orders cannot both take the last unit. A SKU the catalog does not know is a message that can never succeed, so the handler rejects it with a reason instead of retrying:

<<< @/../samples/AspireShop/AspireShop.Inventory/Stock.cs#reserve-stock-handler{csharp}

<<< @/../samples/AspireShop/AspireShop.Inventory/InventoryApp.cs#inventory-messaging{csharp}

A rejected message is kept in quarantine with its reason. An operator fixes the cause (adds the product) and replays the message. The endpoints need the `inventory-admin` role, and the actor is recorded:

<<< @/../samples/AspireShop/AspireShop.Inventory/InventoryApp.cs#quarantine-admin{csharp}

## The saga and its timeout

The saga starts on `OrderPlaced`, asks inventory for stock, and ends when the answer arrives. If no answer arrives before the timeout, it cancels the order and asks inventory to give back any stock it reserved late.

<<< @/../samples/AspireShop/AspireShop.Notifications/OrderSaga.cs#order-saga{csharp}

The saga is not run by the consumer host. The sample hosts it with a `MessageConsumer` of its own:

<<< @/../samples/AspireShop/AspireShop.Notifications/OrderSagaService.cs#saga-receiver{csharp}

The saga schedules its own timeout message, so its contract has to be registered on a queue the saga reads. `AddSagaTimeouts` does that:

<<< @/../samples/AspireShop/AspireShop.Notifications/NotificationsApp.cs#notifications-messaging{csharp}

Notifications are written in batches by one `INSERT`. A batch closes at 50 messages or one second after its first message:

<<< @/../samples/AspireShop/AspireShop.Notifications/NotificationWriter.cs#notification-writer{csharp}

## Health checks and telemetry

Each service exposes `/health` (and `/alive`) in development. The checks cover the outbox relay, the message store, the receivers and, in the notification service, the saga receiver. The AppHost uses `/health` for the resource health shown in the dashboard.

<<< @/../samples/AspireShop/AspireShop.ServiceDefaults/ServiceDefaultsExtensions.cs#service-defaults{csharp}

The `Sinew` meter and activity source are exported through OpenTelemetry. The services send them to the dashboard's OTLP endpoint when the AppHost sets one. The traces page of the dashboard was inspected once, by hand: one order is one trace across the three services. The metrics and logs pages were not inspected, so what they show is not verified here. See [telemetry](/guide/messaging/telemetry).

## Run it

You need the .NET 10 SDK and Docker. From the repository root:

```text
dotnet run --project samples/AspireShop/AspireShop.AppHost --launch-profile http
```

The dashboard is at `http://localhost:15099`. Services are called with a development header instead of a token, and it is accepted only when the environment is `Development`:

```text
X-Demo-Claims: sub=alice;scope=orders.write
```

The README in `samples/AspireShop` lists the three scenarios with the requests to send. To see the saga timeout quickly, give the AppHost a short one: `-- --Shop:Saga:OrderTimeout=00:00:20`.

## Azure Service Bus: configuration only

The sample runs on Storage Queues. The Azure Service Bus emulator is not used: its licence is not an open-source licence, so this repository does not pull or reference its image. Switching a service to Service Bus is a configuration change in the registration, shown here without being run by the sample:

<<< @/../samples/DocSamples/ServiceBus.cs#register-service-bus{csharp}

Key Vault works the same way: `UseKeyVaultKeyProvider` replaces the configuration key provider. It is compiled in the [Key Vault page](/guide/security/key-vault) and was never run against a real vault.

## What the sample does not show

- **Ordered processing.** Azure Storage Queues has no per-key order, and the adapter refuses an ordered subscription. A shop that needs order per customer needs Service Bus sessions. See [ordered processing](/guide/messaging/ordered-processing).
- **Fan-out.** A queue has one consumer. The sample therefore sends each message to the one service that handles it, and the saga reads its own queue. Several consumers of one event need topics.
- **A dead-letter queue.** Storage Queues has none, which is why the sample quarantines.
- **Anything run in a cloud.** Azurite is an emulator. Throttling, latency and limits of a real storage account are not exercised.
- **A durable key.** The development key is random per run and lost on restart, so messages still queued across a restart cannot be decrypted. A real system keeps the key in Key Vault.
- **Sign-in.** The development header is not authentication. In any other environment the sample has no sign-in, and every protected route answers 401.
