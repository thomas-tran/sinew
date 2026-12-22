---
title: Outbox and relay
description: Stage messages in the outbox with your data and relay them to the transport.
type: guide
area: messaging
verified: 5457b84
---

# Outbox and relay

::: info Status
Built and tested in memory and on PostgreSQL (and the EF Core store). Tested on .NET 10 and .NET 11. Not verified: a production-sized outbox, a standby database, a real broker. Decision records: [ADR M1](/adr/M1-dispatcher-to-outbox), [ADR M2](/adr/M2-outbox-ordering).
:::

The outbox makes "save the order and tell other services" atomic. A message is written to a table in the same database transaction as your business data. A relay then sends committed rows to the transport. If the transaction rolls back, nothing is sent; if the relay or the broker fails, the row stays and is sent again.

To publish from your handlers instead of staging by hand, see [publishing integration events](/guide/messaging/publishing-integration-events): `PublishAsync` stages the event in the transaction you make current for the scope. Design background is in [relay](/design/relay) and [message store schema](/design/message-store-schema).

## Stage a message

`MessageStager.StageAsync` encodes the message once, builds its envelope and writes the row through the transaction you pass. It returns the message ID.

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#stage-in-transaction{csharp}

`StageOptions` sets message ID, tenant, correlation, causation, business key, subject, ordering key, expiry, delivery time and headers per message.

### Shards and order

Rows are spread over `MessageStagerOptions.Shards` shards (default 1). A shard is chosen by a stable hash of tenant and ordering key (or of the message ID when there is no key), so all rows of one key go to one shard and are sent in the order their transactions committed. Rows without a key have no order. Do not change the shard count while rows are pending.

### Delayed and cancelled messages

`StageOptions.DeliverAt` holds a message until a time; the relay does not claim it before then. `IStoreTransaction.CancelStagedAsync(messageId, tenant)` removes a staged message that no relay has claimed yet and returns `false` otherwise. A message that was already claimed cannot be recalled; sagas handle that case with a generation check (see [lightweight sagas](/guide/messaging/lightweight-sagas)). [Scheduling](/guide/messaging/scheduling) builds on these two members and adds recurring schedules.

## Run the relay

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#run-relay{csharp}

One cycle, per shard:

1. Acquire or renew the shard lease. A lease has a fencing token that grows with every new acquisition. A shard held by another instance is skipped.
2. Claim up to `BatchSize` due rows in sequence order. A claim lasts `LeaseTtl`. Rows claimed under an older fencing token are adopted at once, so a replacement relay does not wait for the dead one's claims to expire.
3. Send the rows, grouped by destination, in order. The relay renews the lease before each destination's batch after the first, and gives a send at most half of `LeaseTtl`. A send that takes longer is abandoned, its rows are released and the shard backs off.
4. Mark accepted rows sent. The relay names the claimed rows by sequence and carries the fencing token; if fewer rows are marked than were sent, the lease was lost: the relay counts `sinew.relay.lease.lost` and drops the lease. The rows are sent again by the new owner with the same message IDs.
5. Release rows the broker did not accept, which counts an attempt.

Delivery is at least once. A relay that crashes after the broker accepted a batch and before the mark leaves the rows claimed; once the lease expires another relay resends them with the same IDs. Consumers remove the duplicates ([consumer and inbox](/guide/messaging/consumer-and-inbox)).

### Failures and backoff

| Failure | What the relay does |
|---|---|
| Transport throws, or the send outlasts half of `LeaseTtl` | Releases the batch, counts the attempt, and delays the shard with exponential backoff and equal jitter (`BackoffInitial` 500 ms doubling to `BackoffMax` 30 s). A success resets it. |
| `SendBatchException` | Only the rows before the first failed index count as accepted; that row and everything after it are released, so a key's order never inverts. |
| Cancellation | Releases the claimed rows at once, releases its leases, and rethrows. |
| Store throws | `RunOnceAsync` rethrows. `RunAsync` logs, backs off and continues. |
| A claimed row cannot be prepared (unreadable envelope) | Only that shard is affected: the batch is released, the shard backs off, log 102 and `sinew.relay.shard.failures` record it, and the other shards continue. With `UnreadableRows = Quarantine` a damaged row is moved to the quarantine and the shard goes on. See the [runbook](/guide/operations/outbox-runbook). |

`RunAsync` polls: `ActivePollInterval` (50 ms) after a cycle that found work, `IdlePollInterval` (1 s) after an idle one, no wait after a full batch. Stopping it releases the leases. All waiting uses the `TimeProvider`, so tests drive it with a fake clock.

## Limits today

- Polling only. There is no CDC mode and no signal-triggered wake-up.
- Order is commit order, and the PostgreSQL store pays for it: staging transactions take one lock at commit, so they commit one at a time. Staging throughput stops growing with concurrency at about one over the commit latency; measurements and limits are in [ADR M2](/adr/M2-outbox-ordering). Two transactions that stage the same key concurrently are ordered by which commits first, not by which staged first.
- By default a row whose stored envelope cannot be read blocks its shard until an operator acts; other shards keep sending. The [outbox quarantine](/guide/durability/quarantine#outbox-rows) parks such a row instead and gives up per-key order for its ordering key.
- No circuit breaker. Sent rows stay until the [retention](/guide/messaging/retention) loop deletes them, which is off by default.

## Metrics

`sinew.relay.sent`, `sinew.relay.lease.lost`, `sinew.relay.resent`, `sinew.relay.shard.failures` and `sinew.relay.rows.quarantined` are counters with the tag `sinew.shard`. `sinew.relay.batch.size`, `sinew.relay.send.duration` and `sinew.relay.latency` are histograms. See the [metrics reference](/reference/metrics#outbox-and-relay) and [messaging telemetry](/guide/messaging/telemetry).
