---
title: Ordered processing
description: Handle messages of one ordering key one at a time, in order, on the consumer and the relay.
type: guide
area: messaging
verified: 5457b84
---

# Ordered processing

Messages that share an ordering key are handled one at a time, in order. Messages with different keys run in parallel. This page covers the consumer side and the relay side, and says where the guarantee stops.

::: info Status
Built and tested in memory (unit, host and property tests). Not run against a real broker. The Service Bus transport has run against a fake client and the emulator, not a real namespace. Decisions: [ADR M13](/adr/M13-batch-processing-and-ordered-consumption), accepted on 2026-12-07. Not built: ordering across several consumer processes, parking a key behind a poison message under a policy that never gives up, and ordered batches.
:::

## Declare the key

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/BatchOrderingSamples.cs#declare-key{csharp}

## Subscribe in order

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/BatchOrderingSamples.cs#subscribe-ordered{csharp}

`MaxInFlight` is the number of messages in progress, so it is also the number of keys that can run at once. With the default of 1 the subscription is sequential.

## What the consumer guarantees

- **One at a time per key.** The ordering sink queues messages in the order the transport delivered them to this process, and runs the next only when the one ahead has finished. The key is the tenant plus the ordering key, so two tenants' identical keys do not wait for each other. A message with no key is not held back.
- **A retried message parks its key.** When the failure policy says retry, the message is retried in this process after the policy's delay, with a higher delivery count, and the messages behind it wait. It is not given back to the broker, because the broker could deliver the next message first. When the policy rejects the message, or it succeeds, the key moves on.
- **A failure of the consumer itself.** If the consumer throws instead of deciding (the failure policy's store is down, the host is stopping), the message is not settled and the broker will redeliver it. The messages queued behind it are sent back unhandled, and any message of that key that arrives before the failed one returns is also sent back. The failed message goes first when it returns. This hold lasts until it returns or `RetryMaxDelay` has passed, so a message that never returns (dead-lettered by the broker) blocks its key for at most that long.
- **Messages sent back are not counted as attempts.** The broker counts each message it delivers again as a delivery, including one sent back unhandled. The consumer is told the count without them, so `MaxDeliveryAttempts` and `ExponentialRetry` count the times the handler ran. The process remembers the messages it sent back for an hour, and not across a restart or between instances, so a message that comes back to another instance carries the broker's full count. The broker's own limit still counts every delivery: a Service Bus `MaxDeliveryCount` dead-letters a message that is sent back often enough, whatever Sinew counts.
- **Leases.** Waiting and parked messages have their lease renewed every `HookLeaseRenewInterval`.
- **Not for a function trigger.** The ordering sink wraps the consumer only where the host runs the receiver. `SubscriptionSinks.For`, which the [Azure Functions adapter](/guide/transports/azure-functions) uses, returns the consumer without it, so `OrderedByKey` has no effect there and messages of one key can run at the same time.

## Fails at startup when the transport cannot order

`OrderedByKey` makes the host check `TransportCapabilities.Ordering`. A transport that declares `None` stops the host from starting, naming the subscription and the transport. Azure Storage Queues is such a transport: it also refuses an ordered route or subscription itself. Use a broker with sessions or partitions. Azure Service Bus orders per key only for a destination mapped with `requiresSession: true`: the ordering key is the session ID ([Azure Service Bus](/guide/transports/azure-service-bus)).

Also refused at configuration: `OrderedByKey` with `SubscribeBatch`, and with `FailurePolicies.BrokerManaged`. The second would let the broker redeliver a failed message late, which is the overtaking this feature prevents. A custom policy that returns a retry for ever parks its key for ever; there is no cap, because skipping the message would break the order the subscription promises.

## The in-memory transport

The in-memory transport declares `SingleActiveConsumer`. An ordered queue has one receiver, and a second receiver, ordered or competing, fails when it starts. After a consumer failure the receiver takes nothing new until every delivery in flight has come back, so redelivery restores the original order. That wait includes deliveries of other keys.

## The ordering is only as wide as the consumer

The guarantee is per process (or per active consumer). Two instances of a service that both receive an ordered subscription from a transport that hands one key to both are not ordered against each other; a transport must give one key to one receiver at a time, as sessions or partitions do. The conformance case `CK_T06` checks only that an ordered subscription is refused or delivers in send order.

Parallelism is capped by `MaxInFlight`. If every slot is held by messages of one key, other keys wait for a free slot.

## Relay side

The outbox relay keeps order per key under failure. A key maps to one shard by a stable hash of tenant and key (`MessageStager.ShardOf`), a shard is claimed in the order transactions committed, and a send that fails part way gives back only the rows after the first failure, so a retry resends them in order. A property test injects random failures (a throw before the send, a partial accept, a throw after the broker took the batch, a crash before the rows are marked sent), switches relay instances and uses one to four shards. The first delivery of each message arrives in commit order for its key, nothing is lost, and a key is only ever sent from one shard. Repeats happen (the relay is at least once) and are ignored by that test; a consumer must tolerate them, which the inbox does.

Limits that remain:

- **A scheduled message is ordered by its due time.** A message staged first with a later `DeliverAt` does not hold back a message of the same key staged later and due sooner. Do not schedule messages of a key that must stay in order.
- **Order is commit order.** Two transactions that stage one key concurrently are ordered by which commits first.
- **Tell the sending service that the destination is ordered.** Call `messaging.KeepOrder("orders")` in every service that sends to a destination an `OrderedByKey` subscription reads. A process that runs the ordered subscription does this by itself. On RabbitMQ the first sender may create the queue, and only an ordered sender creates it with the single active consumer that the subscription needs. On Service Bus the first send to a destination that is not mapped with `requiresSession: true` fails and the rows wait in the outbox. The relay does not start on a transport that cannot order, such as Storage Queues.
- **Rows for one key that go to different destinations are not ordered against each other.**
- **The outbox quarantine breaks the order of a key.** With `RelayOptions.UnreadableRows` set to `Quarantine`, a damaged row is parked, later messages of its key are sent without it, and a released row is sent after them. The default, `Block`, keeps the order and blocks the shard. See [outbox rows in the quarantine](/guide/durability/quarantine#outbox-rows).

## Metrics

| Metric | Meaning |
|---|---|
| `sinew.ordered.retries` | Retries run in this process while the message kept its key |
| `sinew.ordered.wait` | Time a message waited behind others of its key. Recorded only when it had to wait |
| `sinew.ordered.interrupted` | Messages sent back unhandled because the message ahead failed to settle |
