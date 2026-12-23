---
title: Durable messaging
description: How the outbox, the relay and the consumer inbox make a message commit with your data and arrive at least once with effects applied once.
type: concept
area: durability
verified: 5457b84
---

# Durable messaging

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the in-memory store, PostgreSQL 17.6 in Docker, the EF Core store on PostgreSQL and SQL Server (LocalDB), Azurite, the in-memory transport. Not verified: a real broker, behaviour on a standby database, production scale, any benchmark. Not built: the `[Transactional]` unit of work stage and savepoints, CDC relay mode, signal wake-up, claim check. Decision records: [ADR M1](/adr/M1-dispatcher-to-outbox), [ADR M2](/adr/M2-outbox-ordering), [ADR M3](/adr/M3-consumer-host).
:::

Durable messaging makes a message commit together with the business data that caused it, and then delivers it at least once with each effect applied once. Use it for anything another service must not miss, such as `OrderPlaced`. Use local dispatch for in-process work.

## Definition

The **outbox** is a table in your own database that holds messages written in the same transaction as your business data. The **relay** claims committed outbox rows and sends them to the transport. The **inbox** is a record the consumer writes in the same transaction as the handler's effects, so a redelivered message does not repeat them. See the [glossary](/reference/glossary).

## Context

Two systems cannot commit together: your database and the broker. If you save the order and then send the event, a crash between the two loses the event. If you send first, a rollback leaves an event for an order that does not exist. The outbox moves the send after the commit and makes it retryable. The inbox absorbs the duplicates that retrying causes.

Depends on: a [message store](/guide/stores/) in the same database as your business data, and a transport. Used by: [publishing integration events](/guide/messaging/publishing-integration-events), [sagas](/guide/messaging/lightweight-sagas), [scheduling](/guide/messaging/scheduling) and [idempotency](/guide/durability/idempotency).

## Concepts

### Three local transactions

Each of the three steps is a transaction in one database. No distributed transaction exists.

1. **Producer commit.** Your handler writes business rows and stages the message in one database transaction.
2. **Relay.** After the commit, the relay sends the row and marks it sent.
3. **Consumer commit.** The consumer writes an inbox row, runs the handler and commits the handler's writes with the inbox row. Then it settles the message with the broker.

### Message ID

Every message has an ID, a version 7 UUID in text form unless the caller supplies one with `StageOptions`. It is assigned at staging and never changes. Every resend carries the same ID, and the consumer uses it with the consumer name and tenant as the dedupe key.

### Order is commit order

The outbox `sequence` is drawn at commit, not at insert, so rows are sent in commit order within a shard. A shard is chosen by a stable hash of the tenant and the ordering key (the message ID when there is no key), so the rows of one key are sent in order by one relay at a time. The cost is that staging transactions commit one at a time ([ADR M2](/adr/M2-outbox-ordering)).

### Leases and fencing

A relay holds one lease per shard. Each new acquisition gets a larger fencing token. Marking rows sent matches the token, so a relay that lost its lease cannot overwrite the work of the one that replaced it. The relay renews the lease before each destination's batch.

## How it works

1. `PublishAsync` of an integration event stages a row through the store transaction you made current with `StoreTransactionAccessor.Use`. Nothing is sent. If the transaction rolls back, the row is gone (atomic).
2. The business transaction commits. Rows now have a sequence (atomic with the business data).
3. The relay claims due rows of a shard under the shard lease, in sequence order, up to `BatchSize` (at least once from here on).
4. It sends the batch with the original message IDs and marks accepted rows sent with the fencing token.
5. The consumer records the inbox row, runs the handler and commits (atomic), then settles the message.
6. A crash between 4 and the mark resends the row. The inbox row makes the second delivery a no-op.

![Sequence of the durable path: the service commits the order and the staged event together, the relay claims and sends the row and marks it sent, and the consumer commits an inbox row with the handler's effects before completing the message.](/diagrams/dur-outbox-publish-sequence.svg)

<DiagramInteractive name="dur-outbox-publish-sequence" />

**Reading the diagram.** Participants run left to right: the Orders service, its database, the relay, the transport, the Inventory consumer and its database. Solid arrows are calls, dashed arrows are messages sent to the broker, return arrows settle a message. Read top to bottom. The point to take away: the two COMMIT steps are the only places where business data and message state change together, and everything between them is at least once.

| Step | Who | What is committed | What can fail here |
|---|---|---|---|
| 1 | Handler | Order rows and outbox row | Rollback: nothing is staged |
| 2 | Relay | Claim of due rows | Lease lost: another relay takes the shard |
| 3 | Relay | Nothing | Broker error: rows are released, shard backs off |
| 4 | Relay | Sent mark | Crash before the mark: resend with the same ID |
| 5 | Broker | Nothing | Redelivery after a consumer crash |
| 6 | Consumer | Inbox row, handler effects, staged follow-ups | Rollback: the message is retried |
| 7 | Consumer | Settlement | Crash after commit: redelivery finds the inbox row |

## Using it

The Orders service writes the order and publishes `OrderPlaced` in one PostgreSQL transaction. The contract first:

<<< @/../samples/OutboxShop/Orders.cs#order-placed-contract{csharp}

The handler:

<<< @/../samples/OutboxShop/Orders.cs#place-order-handler{csharp}

The Inventory consumer reserves stock once, however often the message arrives:

<<< @/../samples/OutboxShop/Inventory.cs#inventory-consumer{csharp}

Running the relay is covered on [outbox and relay](/guide/messaging/outbox-and-relay), the consumer on [consumer and inbox](/guide/messaging/consumer-and-inbox), and the hosted services on [consumer host](/guide/messaging/consumer-host).

### What is not atomic

Only writes through the joined store transaction commit with the outbox row. A write to a second database, or a call to an API, inside the handler can repeat on redelivery. Make it idempotent with a downstream key; see [idempotency](/guide/durability/idempotency). If `PublishAsync` runs with no store transaction made current, it stages in its own short transaction and the counter `sinew.outbox.publish` records it with the tag value `own-transaction`. That message is durable but not atomic with your other writes.

## Configuration

| Option | Default | Range | Effect |
|---|---|---|---|
| `SinewMessagingBuilder.Shards` | 1 | 1 or more | Outbox shards, set once for the stager and the relay. Drain the outbox before changing it |
| `RelayOptions.BatchSize` | 100 | 1 or more | Most rows sent per shard and cycle |
| `RelayOptions.LeaseTtl` | 30 s | Positive | Lifetime of a shard lease and of row claims. A broker send that takes longer than half of it is cancelled and its rows are released |
| `RelayOptions.BackoffInitial`, `BackoffMax` | 500 ms, 30 s | Positive | Backoff of a shard after a failed send |
| `RelayOptions.ActivePollInterval`, `IdlePollInterval` | 50 ms, 1 s | Positive | Wait between cycles |
| `RelayOptions.UnreadableRows` | `Block` | `Block` or `Quarantine` | What happens to a damaged row: it blocks its shard, or it is [parked](/guide/durability/quarantine#outbox-rows) and its key loses its order |
| `MessagingHostOptions.RunRelay` | `true` | `true` or `false` | Whether the host runs a relay |

Set the other relay options with `SinewMessagingBuilder.ConfigureRelay`. There is no `Sinew:Relay:*` configuration section. Deleting old rows is on [retention](/guide/messaging/retention). Complete tables: [outbox and relay](/guide/messaging/outbox-and-relay).

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| Handler throws before commit | Order and outbox row roll back together | Nothing staged | Error to the caller | Retry the request |
| Broker unavailable | Rows are released, the shard backs off | At least once, nothing lost | `sinew.outbox.oldest_age` rises | Restore the broker |
| Relay crashes after send, before mark | Lease expires, another relay resends with the same ID | At least once | `sinew.duplicates` at the consumer | None |
| Two relays claim one shard | The stale one fails the fenced mark | No overwrite | `sinew.relay.lease.lost` | None |
| Consumer crashes before commit | Redelivery runs the handler again | Effects once | Retries | None |
| Consumer crashes after commit | Redelivery finds the inbox row and completes | Effects once | `sinew.duplicates` | None |
| Same ID, different payload | Rejected as `IdConflict` | Never applied | Reject reason | See [quarantine](/guide/durability/quarantine) |
| A claimed row cannot be read | Its shard is blocked, other shards continue. With `UnreadableRows = Quarantine` a damaged row is parked and the shard goes on | No reorder; with the quarantine, the row's key loses its order | `sinew.relay.shards.failing` or `sinew.relay.rows.quarantined` above 0 | [Outbox runbook](/guide/operations/outbox-runbook) |

More rows are in [failure behaviour](/guide/operations/failure-behaviour).

## Security considerations

The outbox and inbox hold message payloads in your database. Encrypt contracts that carry personal data ([encryption](/guide/security/encryption)); the payload is then stored as ciphertext. Publishing needs a caller: a scope with no caller is denied. Access to the tables is database access, so restrict it as you restrict business tables.

## Limits and non-goals

- Polling relay only. No CDC mode, no signal wake-up after commit.
- No `[Transactional]` stage and no savepoints: you pass the transaction to `StoreTransactionAccessor.Use` yourself (the EF Core store joins through `Join(db)`).
- By default a row the relay cannot read blocks its shard until an operator acts ([runbook](/guide/operations/outbox-runbook)).
- Sent rows stay until [retention](/guide/messaging/retention) deletes them. Nothing is deleted unless you call `UseRetention`, and then only the kinds you give an age; expired receipts are the one kind it deletes by default.
- Not verified on a standby, at production scale, or with a real broker.
- Delivery is never at most once on this path.

## Operations

| Signal | Name | Healthy |
|---|---|---|
| Relay health check | `OutboxRelayHealthCheck` | Healthy; degraded while a shard backs off, unhealthy when a shard is blocked or cycles fail |
| Store health check | `MessageStoreHealthCheck` | Healthy |
| Gauge | `sinew.outbox.backlog`, `sinew.outbox.oldest_age` | Near 0 and a few seconds |
| Gauge | `sinew.relay.leases.held`, `sinew.relay.shards.failing`, `sinew.relay.shards.backing_off`, `sinew.relay.cycle.age` | Failing 0; cycle age below the lease TTL |
| Counter | `sinew.relay.sent`, `sinew.relay.resent`, `sinew.relay.lease.lost`, `sinew.relay.shard.failures` | Sent rises with traffic |
| Counter | `sinew.duplicates` (tag `sinew.layer`) | Low and steady |

Suggested alerts: `sinew.relay.shards.failing` above 0 for a few minutes; `sinew.outbox.oldest_age` above your delivery target. Runbook: [blocked outbox shard](/guide/operations/outbox-runbook).

## Compare and choose

Use the durable path for any message another service depends on. Use [direct publish](/guide/messaging/direct-publish) for signals you can lose: it skips the outbox and is not atomic. Do the two-step by hand only if you accept the lost-event window described above.

## Related

- [Idempotency, end to end](/guide/durability/idempotency)
- [Idempotency receipts](/guide/durability/idempotency-receipts)
- [Quarantine](/guide/durability/quarantine)
- [Outbox and relay](/guide/messaging/outbox-and-relay)
- [Message stores](/guide/stores/)
- [Relay design](/design/relay)
- [ADR M1](/adr/M1-dispatcher-to-outbox)
