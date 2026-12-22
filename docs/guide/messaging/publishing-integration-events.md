---
title: Publishing integration events
description: Publish an integration event through the outbox and consume it, with a compiled sample.
type: guide
area: messaging
verified: 5457b84
---

# Publishing integration events

An integration event tells other services that something happened. `PublishAsync` does not call anyone: it writes the event to the outbox table, in the same database transaction as the change that caused it. A relay sends committed rows to the transport, and a consumer handles them. If the transaction rolls back, nothing is sent.

::: info Status
Built and tested, on PostgreSQL and in memory. Transports exist for in-process delivery, Azure Storage Queues, Azure Service Bus and RabbitMQ; the Azure ones were not run against the real service, and RabbitMQ only against a single-node container. The [consumer host](/guide/messaging/consumer-host) runs the relay and the receivers. The decisions behind this page are in [ADR M1](/adr/M1-dispatcher-to-outbox).
:::

The sample is `samples/OutboxShop`. A test runs it against PostgreSQL, so the code below is code that works.

## Declare the event

An integration event implements `IIntegrationEvent` and carries `[Message]`, which gives it a wire name and a version. Receivers find the contract by that name, so you can rename or move the C# type without breaking anyone.

<<< @/../samples/OutboxShop/Orders.cs#order-placed-contract{csharp}

## Register messaging

Call `AddSinewMessaging` after `AddSinew()`. It needs a store, a transport and the contracts that may cross the process boundary. `AddContract` reads the name and version from `[Message]`; the `JsonTypeInfo` comes from your own `JsonSerializerContext`, so serialization needs no reflection.

<<< @/../samples/OutboxShop/ShopDatabase.cs#register-shop{csharp}

`AddSinewMessaging` throws when the store or the transport is missing, and when it is called twice. A type with `[Message]` that is not registered with `AddContract` fails at publish time and stages nothing. `AddContract` throws for a type without `[Message]`.

`UseInMemoryStore()` keeps everything in memory for tests. `UsePostgreSql` takes your `NpgsqlDataSource`; create the tables once at start with `PostgreSqlSchema.EnsureAsync` (see [PostgreSQL message store](/guide/stores/postgresql-message-store)). `Shards` is set on the builder and applies to the stager and the relay together.

## Publish in the transaction that holds your writes

You open the transaction that holds your business writes. To make `PublishAsync` stage into it, hand it to the scope with `StoreTransactionAccessor.Use`. For ADO.NET or Dapper on PostgreSQL, `PostgreSqlMessageStore.Join` wraps the connection and transaction you already have; it never commits or rolls back on its own.

<<< @/../samples/OutboxShop/Orders.cs#place-order-handler{csharp}

The order row and the event commit together or not at all. The accessor belongs to the DI scope, not to the async flow: another request, or a task that outlives this scope, never stages into this transaction. Disposing what `Use` returns restores the previous transaction; it does not commit anything.

### When there is no transaction

If no transaction is in use, `PublishAsync` stages the event in a short transaction of its own and commits before it returns. The event is durable, but it is not atomic with anything else you wrote. That is right for an event with no business write behind it, and wrong if you forgot to call `Use`. Nothing fails in that case, so watch the counter `sinew.outbox.publish` with tag `sinew.staging` = `own-transaction`.

### Outside a request or a handler

A background service, start-up code or a job has no caller, so `PublishAsync` is denied with `no-caller-context`. Create the scope with `CreateSystemScope` and give the reason:

<<< @/../samples/OutboxShop/OrderImport.cs#publish-outside-a-handler{csharp}

If the job also writes business data, send a command instead and let its handler write and publish in one transaction. There is no setting for a default system caller; [access](/guide/security/access#background-jobs) says why.

## Send and consume

The relay claims committed rows and sends them ([outbox and relay](/guide/messaging/outbox-and-relay)). A subscription of the [consumer host](/guide/messaging/consumer-host) hands each message to your `IEventHandler<T>`, in one transaction with its inbox record ([consumer and inbox](/guide/messaging/consumer-and-inbox)). With the PostgreSQL store, the handler gets the connection and transaction through `StoreTransactionAccessor.Current`, so its own writes commit with the inbox record.

<<< @/../samples/OutboxShop/Inventory.cs#inventory-consumer{csharp}

## What happens when something fails

Each row of this table has an automated test, on the in-memory store and on PostgreSQL.

| Failure | Outcome |
|---|---|
| The business transaction rolls back, or your code throws after `PublishAsync` | The event was never committed. The relay finds nothing. |
| The process dies after the commit and before the relay sends | The row is committed. Any relay, including one in a restarted process, sends it. |
| The broker rejects the batch | The row stays; the relay backs off and sends it on a later cycle. |
| The relay dies after the broker accepted the batch and before it marked the row sent | The row is sent again after the claim expires, with the same message ID. The inbox runs the consumer's handler once. |

Delivery is at least once. A resend is a real duplicate on the wire; only a consumer with the inbox, or a handler that is idempotent on its own, removes it.

## Limits

- Cross-process delivery depends on the transport. Not verified against a real broker.
- `PublishAsync` itself never calls an `IEventHandler<T>` for an integration event. The consumer host calls it, after the message went through the outbox, the relay and a subscription.
- Events published from a child scope, such as parallel event handlers, do not see the parent transaction and are staged in their own.
- `PublishAsync` copies the caller's tenant into the envelope. It does not set correlation or causation, and it does not copy the user identity. Inside a consumer handler use `ConsumeContext.StageAsync`.
- With no messaging configured, publishing an integration event throws `InvalidOperationException`. It never falls back to local handlers.
- Order is commit order: two transactions that stage the same ordering key at once are ordered by which commits first, not by which staged first ([outbox and relay](/guide/messaging/outbox-and-relay#limits-today)).
- The source generator does not register contracts. You call `AddContract` for each one, and `[OrderingKey]` on a property is not built: pass a lambda to `AddContract`.
- Not built: `PublishToTopicAsync`, best-effort delivery, remote commands through `SendAsync`, and routing by pattern. The EF Core store is built; see [EF Core store](/guide/stores/entity-framework-core).

## Run the sample

Start PostgreSQL, pass its connection string, and run:

```powershell
dotnet run -c Release --project samples/OutboxShop -- "<connection string>"
```

The program starts the host, places one order, waits for the reservation and prints the order and reservation counts.
