---
title: Messaging
description: How Sinew sends events and commands between services with an outbox, a relay, a transport and a consumer, and which messaging features exist today.
type: concept
area: messaging
verified: 5457b84
---

# Messaging

::: info Status
Built. Tested on .NET 10 and .NET 11: contracts and envelope, outbox and relay, consumer with inbox, consumer host, failure policies, quarantine, batches, ordering by key, scheduling and recurring schedules, retention, direct publish, wire profiles and telemetry. Verified against: the in-memory transport and stores, PostgreSQL and SQL Server in containers, fake Azure clients. Not verified: any real broker service. Not built: publishing to a topic, broadcast, route patterns, several transports in one service, local queues, request/reply. Decision records: [ADR M1](/adr/M1-dispatcher-to-outbox), [ADR M3](/adr/M3-consumer-host).
:::

Messaging is how a service tells other services that something happened without calling them. You publish an integration event with the same `IDispatcher` you use for local calls. The framework writes it to a table with your data, sends it later, and runs a handler on the receiving side once for its effects.

## Definition

An **integration event** is a message that leaves the process (`IIntegrationEvent`, named by `[Message]`). The **outbox** holds it until the **relay** sends it. The **consumer** receives it and deduplicates with the **inbox**. See the [glossary](/reference/glossary).

## Context

Without an outbox, "save the order, then publish" can lose or invent events when the process dies between the two steps. Messaging closes that gap on the send side and removes duplicates on the receive side. It sits between your handlers and a broker: [handlers](/guide/handlers/) call it, [stores](/guide/stores/) hold its tables, [transports](/guide/transports/) move bytes.

## Concepts

### Delivery guarantee

Delivery is at least once. A committed event is not lost. A consumer can see it twice, so the inbox, or an idempotent handler, makes the effects once. Nothing delivers at most once except a [direct publish](/guide/messaging/direct-publish) that you do not retry.

### One transport, declared destinations

Each contract names a destination when you register it. The service has one transport. See [routing](/guide/messaging/routing).

### What is not built

There is no best-effort delivery mode, no remote command through `SendAsync`, no topic publishing (a destination can fan out to several consumers on Service Bus and RabbitMQ), no local queue and no request/reply. The [roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md) lists them.

## How it works

1. **Staged.** `PublishAsync` writes an outbox row in the current store transaction, or in a short one of its own. Atomic with your write when you made your transaction current.
2. **Committed.** Business rows and the outbox row commit together, or neither does.
3. **Relayed.** The relay claims committed rows and sends them. At least once, in commit order per ordering key.
4. **Consumed.** The consumer validates the envelope, deduplicates, runs the handlers and writes the inbox record in one transaction, then the transport settles the message.

![Sequence of one order in the Aspire shop: the order and the event commit in one transaction, the relay sends, each consumer commits its inbox row and its own writes](/diagrams/09b-aspire-shop-order-sequence.svg)

<DiagramInteractive name="09b-aspire-shop-order-sequence" />

**Reading the diagram.** This is a sequence diagram. Each vertical lane is a process or a store (shopper, order-api, the orders database, the queue, the consumers and their databases). Arrows are calls or messages, read from top to bottom. A `COMMIT` is one database transaction. The point to take away: the order and the event commit together, and the broker is only touched by the relay after commit.

| Step | Who | What is committed | What can fail here |
|---|---|---|---|
| Place the order | order-api, orders DB | Order row, idempotency receipt and the staged `OrderPlaced`, in one transaction | Rollback: nothing is sent |
| Relay and deliver | Relay, queue | Nothing; the relay marks the row sent after the broker accepts | Broker down: the row stays. Crash after send: resent with the same ID |
| Consume | Consumer, its DB | Inbox row, handler writes and staged follow-ups, in one transaction | Handler throws: the failure policy decides. Duplicate: ignored by the inbox |

See the [Aspire shop sample](/guide/samples/aspire-shop) for the same flow with the failure paths.

## Using it

The Orders service saves the order and publishes `OrderPlaced` in one transaction. Inventory reserves stock once. The compiled sample is `samples/OutboxShop`.

<<< @/../samples/OutboxShop/Orders.cs#place-order-handler{csharp}

<<< @/../samples/OutboxShop/Inventory.cs#inventory-consumer{csharp}

Registration and the rest are on [publishing integration events](/guide/messaging/publishing-integration-events).

## Choosing what to use

| I want to | Use |
|---|---|
| Let other parts of this service react inline | `IEvent` and `PublishAsync` ([handlers](/guide/handlers/events)) |
| Tell other services something happened | `IIntegrationEvent` with `[Message]`, `PublishAsync` |
| Send to a broker with no database write | [Direct publish](/guide/messaging/direct-publish) |
| Do something later or on a timetable | [Scheduling](/guide/messaging/scheduling) |
| Handle messages in bulk | [Batch processing](/guide/messaging/batch-processing) |
| Keep order per key | [Ordered processing](/guide/messaging/ordered-processing) |
| Coordinate several services | [Lightweight sagas](/guide/messaging/lightweight-sagas) |

## Configuration

Registration is `AddSinewMessaging(m => ...)`; the options are on the pages above and in the [configuration reference](/reference/configuration).

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you do |
|---|---|---|---|
| Transaction rolls back | The outbox row rolls back | Nothing sent | Nothing |
| Broker unavailable | Row stays; relay backs off and retries | Not lost | Watch the relay metrics ([telemetry](/guide/messaging/telemetry)) |
| Relay dies after send, before marking sent | Row resent with the same ID | At least once | Consumer deduplicates |
| Handler throws | The failure policy retries or rejects | See [consumer lifecycle](/guide/messaging/consumer-lifecycle) | Fix or [replay](/guide/messaging/consumer-lifecycle) |

## Security considerations

The envelope carries the tenant. `PublishAsync` does not copy the user identity into it. Payloads can be encrypted per contract ([encryption](/guide/security/encryption)). A consumer runs as a workload caller, never as the original user.

## Limits and non-goals

Not verified against a real broker. Ordering per key depends on the transport; see [ordered processing](/guide/messaging/ordered-processing). See each page for its limits.

## Operations

Metrics, traces and log scopes: [messaging telemetry](/guide/messaging/telemetry). Cleaning old rows: [retention](/guide/messaging/retention).

## Compare and choose

Use messaging when work must cross a process boundary and survive failure. Use a local call when it need not.

## Troubleshooting

- `PublishAsync` throws `InvalidOperationException` for an integration event: messaging is not configured, call `AddSinewMessaging`.
- A type with `[Message]` fails at publish: register it with `AddContract<T>`; the attribute alone does not register it.
- The event arrives but no handler runs: the consumer rejects it as `NoHandler`; subscribe the destination and provide an `IEventHandler<T>`.

## Related

- [Sending and publishing](/guide/messaging/sending-and-publishing)
- [Outbox and relay](/guide/messaging/outbox-and-relay)
- [Consumer and inbox](/guide/messaging/consumer-and-inbox)
- [Durability](/guide/durability/)
