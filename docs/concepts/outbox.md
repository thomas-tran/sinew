---
title: Outbox
description: How the transactional outbox saves a message in your own database in the same transaction as your data, so a message is never lost and never sent for a change that rolled back.
type: concept
area: durability
verified: 5457b84
---

# Outbox

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the in-memory store, PostgreSQL 17.6 in Docker, and the EF Core store on PostgreSQL and SQL Server (LocalDB). Not verified: a production-sized outbox, a standby database, a real broker. Not built: the `[Transactional]` unit of work, `PublishToTopicAsync`, a signal wake-up of the relay, change-data-capture mode. Decision records: [ADR M1](/adr/M1-dispatcher-to-outbox), [ADR M2](/adr/M2-outbox-ordering), [ADR M4](/adr/M4-efcore-store).
:::

The outbox makes "save the order and tell other services" one atomic step. You need it whenever a database change and a message must both happen or both not happen.

## Definition

The **outbox** is a table in your service's own database. A message is written to it in the same database transaction as your business data. A [relay](/concepts/relay) sends the committed rows to the transport later. See the [glossary](/reference/glossary).

## Context

A service that saves an order and then sends `OrderPlaced` can fail between the two steps. If it sends first, it announces an order that may roll back. If it saves first, a crash loses the announcement. A broker and a database cannot share one transaction, so the outbox puts the message in the database. The outbox depends on a [store](/concepts/stores) in the same database as your data and is read by the relay.

## Concepts

### Staging

To stage is to write an outbox row through a store transaction. `PublishAsync` of an integration event stages it. `MessageStager.StageAsync` is the low-level form when you hold the transaction and have no dispatcher. Staging encodes the payload once and builds the envelope; the relay later sends those bytes unchanged.

### The scope-bound transaction

You open the transaction that holds your business writes and make it current for the DI scope with `StoreTransactionAccessor.Use`. `PublishAsync` stages into it. The accessor belongs to the scope, not to the async flow, so another request or a detached task never stages into your transaction. If no transaction is current, `PublishAsync` stages the event in a short transaction of its own: durable, but not atomic with anything else. That case is counted as `own-transaction` on `sinew.outbox.publish`.

### Commit order

The outbox sequence is assigned when the transaction commits, not when the row is inserted, so rows are sent in the order their transactions committed. The cost is that staging transactions commit one at a time on PostgreSQL; the limits are in [ADR M2](/adr/M2-outbox-ordering).

### Shards

Rows are spread over shards by a stable hash of tenant and ordering key, so all rows of one key go to one shard and keep their order. Do not change the shard count while rows are pending.

## How it works

1. Your code begins a transaction and writes business rows. Atomic with the next step.
2. `PublishAsync` stages the event in that transaction. Atomic with step 1.
3. You commit. The order and the event become visible together, or a rollback removes both.
4. The relay claims due rows, sends them and marks them sent. At least once from here on.
5. The consumer records an inbox row with its effects, so a duplicate does nothing twice.

![Sequence of the durable path: the service commits the order and the staged event together, the relay claims and sends the row and marks it sent, and the consumer commits an inbox row with the handler's effects before completing the message.](/diagrams/dur-outbox-publish-sequence.svg)

<DiagramInteractive name="dur-outbox-publish-sequence" />

### Reading the diagram

Lifelines are the Orders service and its database, the relay, the transport, and the Inventory consumer and its database. Read the numbered arrows from 1 to 7. The point to take away: steps 1 and 6 are atomic, and everything between them is at least once, so duplicates are removed by the inbox rather than prevented.

| Step | Who | What | Atomic or at least once | What can fail here |
|---|---|---|---|---|
| 1 | Orders service | Insert order, stage `OrderPlaced`, commit | Atomic | A rollback stages nothing |
| 2 | Relay | Claim due rows under a shard lease | Fenced | Lost lease: another relay takes over |
| 3 | Relay | Send with the original message ID | At least once | Broker down: batch released, backoff |
| 4 | Relay | Mark sent, fenced | Conditional | A crash here resends the row |
| 5 | Transport | Deliver `OrderPlaced` | At least once | Redelivery with a higher delivery count |
| 6 | Consumer | Inbox row, reserve stock, commit | Atomic | A rollback retries the message |
| 7 | Consumer | Complete the message | n/a | A duplicate stops at the inbox row |

## Using it

Declare and register the event, then publish inside the transaction that holds your writes:

<<< @/../samples/OutboxShop/Orders.cs#order-placed-contract{csharp}

<<< @/../samples/OutboxShop/Orders.cs#place-order-handler{csharp}

To stage by hand with a transaction in your hand:

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#stage-in-transaction{csharp}

## Configuration

| Option | Default | Valid range | Effect |
|---|---|---|---|
| `SinewMessagingBuilder.Shards` | 1 | 1 or more | Number of outbox shards; do not change with rows pending |
| `StageOptions.DeliverAt` | now | a time | The relay does not claim the row before it |
| `StageOptions.OrderingKey` | from the contract | text | Chooses the shard and the order |
| `RetentionOptions.SentOutbox` | none (off) | a time span | Age at which sent rows are deleted |

See the [configuration reference](/reference/configuration).

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| Business transaction rolls back | Staged row is removed with it | Nothing sent | No outbox row | Nothing |
| Crash after commit, before send | Any relay sends the committed row | Never lost | A short delay | Nothing |
| `PublishAsync` with no transaction | Stages in its own short transaction | Durable, not atomic with your writes | `own-transaction` on `sinew.outbox.publish` | Call `Use` around your transaction |
| Contract not registered | Fails at publish, stages nothing | No partial row | An exception | Register it with `AddContract<T>` |
| Cancel after the relay claimed the row | `CancelStagedAsync` returns `false` | The message is sent | `sinew.schedule.cancelled` with `not-cancellable` | Handle the late message |

## Security considerations

Outbox rows hold the encoded payload in your database, so database access control protects them. Mark a message `[Encrypted]`, or register it with `encrypt: true`, to store and send an AES-256-GCM ciphertext; the row, the relay's bytes and the inbox record then hold no plaintext. The tenant leads every key. See the [security model](/concepts/security-model).

## Limits and non-goals

Polling only: no CDC mode and no signal wake-up. Without retention the table grows; enable `UseRetention`. Children scopes (parallel event handlers) do not inherit the current transaction. Exactly-once delivery is not provided. A payload over the transport's limit needs a [claim check](/guide/durability/claim-check). Not verified: behaviour at production scale.

## Operations

| Signal | Name | Meaning |
|---|---|---|
| Counter | `sinew.outbox.publish` (`sinew.staging`) | Events staged, counted at staging |
| Gauge | `sinew.outbox.backlog` | Rows due and not yet sent |
| Gauge | `sinew.outbox.oldest_age` | Seconds the oldest due row has waited |
| Health check | `OutboxRelayHealthCheck`, `MessageStoreHealthCheck` | Relay and store state |

Alert on `sinew.outbox.oldest_age` growing and on `sinew.outbox.backlog` that does not fall. The [outbox runbook](/guide/operations/outbox-runbook) has the steps. Names are in the [metrics reference](/reference/metrics).

## Compare and choose

| Need | Use |
|---|---|
| A message that must follow a database commit | The outbox |
| An event with no database write behind it, best effort | [Direct publish](/guide/messaging/direct-publish): sends at once, not atomic |
| A message to send later | `StageOptions.DeliverAt` or the [scheduler](/guide/messaging/scheduling) |
| Several services in one transaction | Not possible; use a [saga](/concepts/sagas) |

## Related

- [Publishing integration events](/guide/messaging/publishing-integration-events), [outbox and relay guide](/guide/messaging/outbox-and-relay)
- [Message store schema design](/design/message-store-schema)
- [ADR M1](/adr/M1-dispatcher-to-outbox), [ADR M2](/adr/M2-outbox-ordering)
- Samples: `samples/OutboxShop`, `samples/EfCoreShop`

## Next steps

Read [relay](/concepts/relay). To build it, follow [tutorial 3](/tutorials/reliable-messaging-with-the-outbox).
