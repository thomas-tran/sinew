---
title: Ordering and batching
description: How a consumer handles messages with the same key one at a time in order, and how it handles many messages in one transaction as a batch.
type: concept
area: messaging
verified: 5457b84
---

# Ordering and batching

::: info Status
Built and tested in memory (unit, host and property tests with fixed seeds). Tested on .NET 10 and .NET 11. Verified against: the in-memory transport, and the outbox relay under random send faults with one to four shards. Not verified: any real broker, ordering across processes. Not built: ordered batches, item-level reject from a batch handler, a store-backed parked-key table, per-message spans in a batch, the `[Batch]` and `[OrderingKey]` attributes, generator discovery of `IBatchHandler<T>`. Decision record: [ADR M13](/adr/M13-batch-processing-and-ordered-consumption).
:::

Ordering and batching change how a consumer takes messages from the transport. You need ordering when events about one thing must be handled in the order they happened, and batching when handling messages one by one costs too much.

## Definition

An **ordering key** is a value on a message (the order ID, the SKU). Messages with the same key and tenant are handled one at a time, in order; messages with different keys run in parallel. A **batch** is a group of messages from one tenant that one handler processes in one store transaction. See the [glossary](/reference/glossary).

## Context

Both are consumer-side choices on a subscription of the [consumer](/concepts/inbox-and-idempotency). Order has two halves. The [relay](/concepts/relay) sends the rows of one key through one shard in commit order. The consumer then keeps that order while it handles and retries. Without the consumer half, a retried message could finish after the next one. Batching reduces the transactions and round trips when a consumer writes many small rows.

## Concepts

### Per-key lanes

An ordered subscription has one lane per key. The ordering sink runs the next message of a lane only when the one ahead has finished. The lane is the tenant plus the key, so two tenants with the same key do not wait for each other. A message with no key is not held back.

### A retry holds the key

When the failure policy says retry, the message is retried in this process after the policy's delay and the messages behind it wait. It is not given back to the broker, because the broker could deliver the next message first. If the consumer itself throws instead of deciding, the message is not settled, the messages behind it are sent back unhandled, and the key is held until the failed one returns or `RetryMaxDelay` passes. A message sent back is not counted as a delivery attempt when it runs, so a retry limit counts only the times the handler ran.

### Capability check

`OrderedByKey` makes the host check `TransportCapabilities.Ordering`. A transport that declares `None` stops the host from starting. Azure Storage Queues is such a transport.

### Batches

A batch closes when it reaches `MaxSize` or when `MaxWait` has passed since its first message. The batch is the unit of work: one store transaction holds the inbox rows of every message, the handler's writes and every message the handler stages. Settlement is per message, so the transport needs no batch support. If a batch fails and `IsolateFailures` is on, the transaction rolls back and each message is run again alone.

## How it works

Ordered consumption, per delivered message:

1. The transport delivers a message to the ordering sink, which finds its lane.
2. If a message of the lane is running, it waits. Waiting messages have their lease renewed.
3. When it runs, the normal consumer path applies: inbox, handler, commit, settle.
4. On a retry decision, the lane stays held while the message is retried here.

Batched consumption:

1. Messages of one tenant gather in an open batch until `MaxSize` or `MaxWait`.
2. One transaction begins. Inbox rows are written in message-ID order, so two batches that share messages lock in the same order.
3. The batch handler runs once for the messages the inbox did not mark as duplicates. All writes are atomic.
4. The transaction commits and each message is settled on its own.

No existing diagram shows the lanes or the batch trigger, so the steps and the table below carry the explanation.

| State of a lane | Meaning | Entered when | Left when |
|---|---|---|---|
| Idle | No message of the key is running | No message waits | A message arrives |
| Running | One message is being handled | Its turn comes | It succeeds, is rejected or is retried |
| Held for retry | The message is being retried here | The policy returns retry | It succeeds, is rejected or `RetryMaxDelay` passes |

## Using it

Declare the ordering key on the contract and subscribe in order:

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/BatchOrderingSamples.cs#declare-key{csharp}

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/BatchOrderingSamples.cs#subscribe-ordered{csharp}

Write a batch handler and subscribe it:

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/BatchOrderingSamples.cs#batch-handler{csharp}

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/BatchOrderingSamples.cs#subscribe-batch{csharp}

## Configuration

| Option | Default | Effect |
|---|---|---|
| `SubscriptionOptions.OrderedByKey` | false | Handle messages of one key one at a time |
| `SubscriptionOptions.MaxInFlight` | 1 | Messages in progress, so also keys running at once |
| `BatchOptions.MaxSize` | 100 | Most messages in a batch |
| `BatchOptions.MaxWait` | 1 s | Longest a message waits for its batch to fill |
| `BatchOptions.MaxConcurrentBatches` | 1 | Batches running at once |
| `BatchOptions.IsolateFailures` | true | Rerun each message alone after a failed batch |
| `BatchOptions.LeaseRenewInterval` | 10 s | How often held messages have their lease renewed |

`OrderedByKey` is refused with `SubscribeBatch` and with `FailurePolicies.BrokerManaged`. See the [configuration reference](/reference/configuration).

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| Ordered message fails, policy retries | Retries in this process; the key waits | Later messages of the key do not overtake | `sinew.ordered.retries` | Fix the cause; the lane resumes |
| Consumer throws instead of deciding | Sends queued messages back unhandled | Order restored on redelivery | `sinew.ordered.interrupted` | Check the store and the host |
| Transport cannot order | Host fails at start | Nothing runs unordered | A startup error naming the subscription | Use a broker with sessions or partitions |
| Batch handler throws | Rolls back; reruns each message alone | Messages that succeed alone commit | `sinew.batch.isolations`, outcome `failed` | Fix the failing message |
| Database down during a batch | Isolation fails each message in turn | N extra attempts | `sinew.batch.duration` `failed` | Restore the database; consider `IsolateFailures` off |

## Security considerations

A batch runs under one tenant's workload caller, so batches never mix tenants. The ordering key is plaintext in the envelope; do not use personal data as a key. A poison message can hold its key until an operator acts, which a hostile producer could use to stall one key; limit who can produce to the destination.

## Limits and non-goals

The guarantee is per process: two consumer instances that both receive one key from a transport that hands the key to both are not ordered against each other. The transport must give a key to one receiver at a time, as sessions or partitions do. A scheduled message is ordered by its due time, not its staging time. The relay does not pass the ordered flag to the transport. Rows of one key for different destinations are not ordered against each other. The opt-in [outbox quarantine](/guide/durability/quarantine#outbox-rows) lets the later messages of a key pass a damaged row. A custom policy that retries forever parks its key forever. A stop can wait up to `MaxWait` for a partial batch.

## Operations

| Signal | Name | Meaning |
|---|---|---|
| Counter | `sinew.ordered.retries` | Retries run while the message kept its key |
| Counter | `sinew.ordered.interrupted` | Messages sent back unhandled |
| Histogram | `sinew.ordered.wait` | Time a message waited behind its key |
| Histogram | `sinew.batch.size`, `sinew.batch.wait`, `sinew.batch.duration` | Batch size by trigger, latency added, handler time |
| Counter | `sinew.batch.isolations` | Batches rerun one message at a time |

Alert on a rising `sinew.ordered.wait` and on `sinew.batch.isolations` outside deployments. Names are in the [metrics reference](/reference/metrics).

## Compare and choose

| Need | Use |
|---|---|
| Events about one order in order | `OrderedByKey` on a broker with sessions or partitions |
| Many small independent writes | A batch subscription |
| Both | Not built: ordered batches |
| Parallel work, order irrelevant | A subscription with `MaxInFlight` above 1 |

## Related

- [Ordered processing guide](/guide/messaging/ordered-processing), [batch processing guide](/guide/messaging/batch-processing), [handler batching](/guide/handlers/batching), [partitioning](/guide/messaging/partitioning)
- [Consumer host design](/design/consumer-host)
- [ADR M13](/adr/M13-batch-processing-and-ordered-consumption)

## Next steps

Read [transports](/concepts/transports).
