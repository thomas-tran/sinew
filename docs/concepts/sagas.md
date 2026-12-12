---
title: Sagas
description: How a lightweight saga coordinates a short process across services with stored state, correlation, timeouts, compensation and tombstones.
type: concept
area: messaging
verified: 5457b84
---

# Sagas

::: info Status
Built and tested in memory and on PostgreSQL. Tested on .NET 10 and .NET 11. Not verified against a real broker. Not built: saga subscriptions through the consumer host (a saga is registered on a `MessageConsumer`), the `[Saga]` attribute and generator discovery, analyzers SNW0401 and SNW0402, `Reply`, preservation of unknown state members, `Supersedes`, the `sinew.saga.active` gauge, saga correlation as the ordering key. Decision records: [ADR M5](/adr/M5-scheduling-and-idempotency), [ADR M10](/adr/M10-consumer-lifecycle-and-failure-policies).
:::

See also [Sagas](/guide/sagas) for how a saga handles each message and [Lightweight sagas](/guide/messaging/lightweight-sagas) for registering one; this page is the short concept summary.

A saga is a small state machine that reacts to messages from several services and decides an outcome. You need one when a business process spans services and must compensate when a step fails, as checkout does.

## Definition

A **saga** is a class derived from `Saga<TState>` whose state is stored between messages and whose handlers are synchronous methods that record effects. A **correlation** is the value that ties every message of one process to one saga instance. A **tombstone** is the stored record of a completed saga, kept so late messages are handled. See the [glossary](/reference/glossary).

## Context

Several services each commit their own database, so no transaction spans them. A saga is the record of where one process stands. It sits in the [consumer](/concepts/inbox-and-idempotency) and uses the [store](/concepts/stores) and the [outbox](/concepts/outbox): its state, the messages it sends and the consumer's inbox row commit together. Without a saga, each service keeps part of the process in its own code and nobody can answer "what happened to order 42".

## Concepts

### Effect buffering

`Send`, `Publish`, `Schedule` and `Complete` do nothing when called. They record an effect that the runtime applies after the handler returns, in the same transaction as the state. That is what makes running a handler again after a conflict safe. Handlers do no I/O.

### Correlation and tenant

The correlation is a function on the definition that returns a string. The runtime combines it with the tenant and the saga name, so two tenants with the same order ID never share an instance. A saga name is part of the storage key: do not rename it once instances exist.

### Optimistic concurrency

State has a version. A write succeeds only if the version is the one that was loaded. If two messages race (a timeout and a reply), one commits and the other reloads and runs again, up to `SagaOptions.ConflictRetries` times. This is the guard, not scheduling: a saga usually consumes several queues at once.

### Timeouts and tombstones

When a definition has a `Timeout`, starting an instance stages a timeout message with a generation. A timeout that arrives after completion or for another generation is stale and is discarded. `Complete` marks the instance completed and sets a purge time, `Retention` (7 days by default). A late message runs the handler against the tombstone, so a payment authorized after the order was cancelled can be voided.

### Not found

A non-starter message that finds no instance may have overtaken its starter or arrived after the purge. For `NotFoundRetryWindow` the consumer retries it with backoff. After that a `NotFound` handler may send compensations, or the message is rejected as `SagaNotFound`.

## How it works

1. The consumer begins a transaction and records its inbox row. Atomic with the steps below.
2. The saga loads by key. A `StartedBy` message creates an instance; another message follows the not-found path.
3. A message ID among the last 32 of the instance is a duplicate and is skipped.
4. The handler runs and records its effects.
5. The saga record is written first (insert, or update with the loaded version), then the effects are staged. A conflict therefore throws before anything else is in the transaction and the runtime reloads and re-runs.
6. The transaction commits, then the message completes. A crash after the commit is redelivered and stops at the inbox row.

![Failure paths of the order flow: the order saga starts, requests a stock reservation, handles StockReserved, times out and releases stock, and a rejected reserve request goes to quarantine where an operator fixes the data and replays it.](/diagrams/09c-aspire-shop-failure-paths.svg)

<DiagramInteractive name="09c-aspire-shop-failure-paths" />

### Reading the diagram

Lanes are the order saga, the inventory consumer and quarantine with the operator. Arrows are messages or timers. The failure branches are the rejection into quarantine and the replay back, and the timer that leads to a cancel and a release. The point to take away: every failure path ends in either a compensation message or a record an operator can act on, never in silence.

| Failure | Detection | Recovery |
|---|---|---|
| Reserve request rejected | The handler rejects the message | It lands in quarantine; an operator fixes data and replays |
| Reservation never answered | The saga timeout fires | The saga cancels and sends a release |
| Release arrives before the reservation | Inventory's release handler records the order as released (application code) | The later reservation is refused |

## Using it

A saga is a class, registered with a definition on the consumer that listens to its messages:

<<< @/../tests/Sinew.Messaging.Tests/Checkout/CheckoutSaga.cs#checkout-saga{csharp}

<<< @/../tests/Sinew.Messaging.Tests/Checkout/CheckoutSaga.cs#checkout-definition{csharp}

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#wire-saga{csharp}

If any saga declares a timeout, register the timeout message with `AddSagaTimeouts(destination)` on the messaging builder and make the destination one the saga's consumer listens on.

## Configuration

| Option | Default | Effect |
|---|---|---|
| `SagaOptions.ConflictRetries` | 3 | Inline retries after a version conflict |
| `SagaOptions.NotFoundRetryWindow` | 2 minutes | How long a non-starter is retried before the not-found path |
| `SagaOptions.RecentMessageIds` | 32 | Processed message IDs kept per instance |
| `SagaDefinition.Timeout` | none | Time after start at which `OnTimeout` runs |
| `SagaDefinition.Retention` | 7 days | How long a completed saga stays as a tombstone |
| `MessagingHostOptions.SagaPurgeBatchSize` | 500 | Tombstones purged per maintenance cycle |

See the [configuration reference](/reference/configuration).

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| Timeout and reply race | One commits; the other reloads and re-runs | One transition per version | `sinew.saga.conflicts` | Nothing |
| Duplicate message | Skipped by the inbox or `RecentMessageIds` | Effect applied once | `sinew.duplicates` with `sinew.layer` `saga` | Nothing |
| Reply after completion | Handler runs on the tombstone | Late messages not lost | `sinew.saga.late_messages` | Write the handler to compensate |
| Message overtakes its starter | Retried for `NotFoundRetryWindow` | Starter not blocked | `sinew.saga.not_found` `retried` | Declare `StartedBy` |
| No instance after the window | `NotFound` handler or reject `SagaNotFound` | Never silently dropped | `not_found` `ignored` or `quarantined` | Replay from quarantine |
| Stale timeout | Discarded | A timeout never acts on the wrong instance | `sinew.saga.timeout.stale` | Nothing |
| Handler throws | Rolls back; the buffered effects are dropped | No partial effects | Consumer retry | Fix the handler |

## Security considerations

A saga acts with the consumer's `Workload` identity and trusts the correlation in the message, so check what a message may do in the handler, not only that it correlates. State is stored in your database; do not put secrets in it. Tombstones outlive the process, so put only what a late message needs in them.

## Limits and non-goals

Sagas are for short, small processes: a few steps, minutes to hours, no human input, state in one small document. Long, branching or human-approval flows need a workflow engine; the Durable Task integration is not built. Compensating handlers must be idempotent and order-tolerant at the receiver, because the framework does not order messages across queues. Unknown state members are not preserved, so a rolling upgrade that adds a field needs `[JsonExtensionData]` on your state. Not verified against a real broker.

## Operations

| Signal | Name | Meaning |
|---|---|---|
| Counter | `sinew.saga.started`, `sinew.saga.completed` | Instances started and completed |
| Counter | `sinew.saga.timeouts`, `sinew.saga.timeout.stale` | Valid and stale timeouts |
| Counter | `sinew.saga.conflicts` | Version conflicts; a rising rate is a health signal |
| Counter | `sinew.saga.late_messages`, `sinew.saga.not_found` | Tombstone hits, not-found results |
| Span | `saga {name}` | One per attempt |

All saga counters carry the tag `sinew.saga`. Alert on `sinew.saga.timeouts` rate and on `sinew.saga.not_found` with `quarantined`. Names are in the [metrics reference](/reference/metrics).

## Compare and choose

| Need | Use |
|---|---|
| A short process across services with compensation | A saga |
| A process of days or with human steps | A workflow engine (not built here) |
| One handler reacting to one event | An [event handler](/concepts/handler) |
| A delayed message without state | The [scheduler](/guide/messaging/scheduling) |

## Related

- [Sagas guide](/guide/sagas), [lightweight sagas](/guide/messaging/lightweight-sagas)
- [Saga design](/design/sagas)
- Sample: `samples/AspireShop`, tutorial [a saga across services](/tutorials/a-saga-across-services)

## Next steps

Read [ordering and batching](/concepts/ordering-and-batching). To build a saga, follow [tutorial 5](/tutorials/a-saga-across-services).
