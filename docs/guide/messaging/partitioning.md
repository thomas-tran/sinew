---
title: Partitioned sequential processing
description: Per-key ordering on the send side (outbox shards) and the receive side (OrderedByKey), and the partitioning features that are not built.
type: concept
area: messaging
verified: 5457b84
---

# Partitioned sequential processing

::: info Status
Built and tested in memory (unit, host and property tests). Tested on .NET 10 and .NET 11: outbox shards by ordering key, and `OrderedByKey` on a subscription. Not run against a real broker. Not built: shard lanes on the consumer side, parked keys under a policy that never gives up, rebalancing, ordering across several consumer processes on a transport that cannot hand one key to one receiver. Decision record: [ADR M13](/adr/M13-batch-processing-and-ordered-consumption).
:::

Some messages must be handled one at a time and in order: every event of one order, every stock change of one SKU. Messages about different keys should still run in parallel. This is **partitioned sequential processing**: order within a key, parallelism across keys. The ordered handling itself is described on [ordered processing](/guide/messaging/ordered-processing); this page explains how the pieces fit and what is missing.

## Definition

An **ordering key** is a string you choose per message (for example the order ID). Messages with equal tenant and key are handled sequentially. See the [glossary](/reference/glossary).

## Context

Two places can break order: the send side (rows staged and relayed) and the receive side (concurrent handlers, retries). Sinew covers both, with different mechanisms. Without them a retry of message 1 can be overtaken by message 2.

## Concepts

### The key

You pass a function to `AddContract<T>(..., orderingKey: m => m.OrderId)`. It is read when the message is staged and written to the envelope. See [envelope and contracts](/guide/messaging/envelope-and-contracts).

### Shards (send side)

`SinewMessagingBuilder.Shards` (default 1, minimum 1) sets the number of outbox shards for the stager and the relay together. A stable hash of tenant and key chooses the shard, so one key always uses one shard, and a shard is relayed in commit order. Changing the count while rows are pending moves keys to other shards: drain the outbox first.

### OrderedByKey (receive side)

`SubscriptionOptions.OrderedByKey` handles one key at a time. A retried message parks its key in this process. The host refuses to start when the transport declares `OrderingModel.None`, and refuses `OrderedByKey` together with `SubscribeBatch` or `FailurePolicies.BrokerManaged`.

## How it works

1. The contract's key function runs at staging; the key goes into the envelope and the outbox row.
2. The stager picks the shard from tenant and key.
3. The relay sends each shard in order and gives back only the rows after the first failure.
4. The transport delivers to the receiver. The ordering sink runs the next message of a key only when the one ahead has finished.

The guarantee is at least once; a consumer still sees repeats, and the inbox removes them.

## Using it

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/BatchOrderingSamples.cs#declare-key{csharp}

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/BatchOrderingSamples.cs#subscribe-ordered{csharp}

## Configuration

| Option | Default | Valid range | Effect |
|---|---|---|---|
| `SinewMessagingBuilder.Shards` | 1 | 1 or more | Outbox shards for the stager and the relay |
| `SubscriptionOptions.OrderedByKey` | `false` | `true` or `false` | One message per key at a time in this process |
| `SubscriptionOptions.MaxInFlight` | 1 | 1 or more | Messages in progress, so also keys running at once |

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| A handler fails and the policy retries | Retries in process after the policy's delay; the next message of the key waits | No overtaking | Rising delivery count | Fix the handler |
| The consumer itself fails | Does not settle; messages behind it go back unhandled | Order restored on redelivery | Redelivery | None |
| Transport cannot order | The host does not start | Fail fast | Start-up exception naming the subscription | Use a transport with sessions or partitions |

Details and limits: [ordered processing](/guide/messaging/ordered-processing).

## Security considerations

The key is stored and sent as a plain envelope attribute, in logs and in the outbox table. Do not put personal data in it.

## Limits and non-goals

- The receive-side guarantee holds inside one process, or one active consumer. Not verified across several processes on a real broker.
- A scheduled message is ordered by its due time, not by staging.
- With the opt-in [outbox quarantine](/guide/durability/quarantine#outbox-rows), a damaged row leaves its shard and later messages of its key are sent without it.
- Not built: shard lanes, parked-key policies, rebalancing, hot-key mitigation. See the [roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md).

## Operations

The consumer metrics are on [telemetry](/guide/messaging/telemetry). Not verified: a metric specific to parked keys.

## Compare and choose

Use `OrderedByKey` when order matters per key. Leave it off when handlers are idempotent and order-free: it limits parallelism to the key count.

## Troubleshooting

- The host does not start with "is OrderedByKey, but transport ... cannot order messages": the transport declares no ordering. Pick another transport.
- Start-up error "is both a batch subscription and OrderedByKey": use one.
- One key blocks the rest: a message of that key keeps failing under a retry policy. Reject it or fix the handler.

## Related

- [Ordered processing](/guide/messaging/ordered-processing)
- [Outbox and relay](/guide/messaging/outbox-and-relay)
- [ADR M13](/adr/M13-batch-processing-and-ordered-consumption)
