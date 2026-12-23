---
title: Relay
description: How the relay claims committed outbox rows under a shard lease, sends them to the transport at least once, and marks them sent with a fencing token.
type: concept
area: durability
verified: 5457b84
---

# Relay

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the in-memory store and transport, PostgreSQL 17.6 and the conformance kit, including relay kill and takeover in memory. Not verified: a real broker, a standby database, a process kill against PostgreSQL. Not built: change-data-capture mode, signal wake-up, a circuit breaker, per-tenant fair scheduling. Decision records: [ADR M2](/adr/M2-outbox-ordering), [ADR M3](/adr/M3-consumer-host).
:::

The relay is the worker that moves committed outbox rows to the transport. You need it in every service that publishes integration events.

## Definition

The **relay** is a loop that, for each shard, takes a lease, claims due outbox rows, sends them through a transport sender and marks the accepted rows sent. A **lease** is a time-limited right to work on a shard. A **fencing token** is a number that grows with every new lease, so a stale worker cannot overwrite a newer one. See the [glossary](/reference/glossary).

## Context

The [outbox](/concepts/outbox) only stores messages. Something has to send them after the commit, survive crashes and broker outages, and keep per-key order. The relay does that. It reads from the [store](/concepts/stores) and writes to the [transport](/concepts/transports). Without it, rows stay in the table.

## Concepts

### Lease and fencing

A shard is worked by one relay at a time. The relay acquires or renews the shard lease each cycle. A new acquisition always gets a larger fencing token. Rows claimed under an older token are adopted at once, so a replacement relay does not wait for a dead one's claims to expire. A mark carries the token, and the store applies it only to rows claimed under that token.

### At least once

The relay sends first and marks afterwards. A crash between the two leaves the rows claimed; when the lease expires another relay sends them again with the same message ID. The inbox of the consumer removes the duplicate. The relay never marks a row it did not send.

### Order

Rows are claimed in commit order. If a batch fails part way (`SendBatchException`), only the rows before the first failed index count as accepted; that row and the rest are released, so the order of a key never inverts.

## How it works

One cycle, per shard:

1. Acquire or renew the shard lease. A shard held by another instance is skipped.
2. Claim up to `BatchSize` due rows in commit order. The claim lasts `LeaseTtl`.
3. Send the rows, grouped by destination, in order. At least once. Before each destination after the first, renew the lease; if that fails, stop. A send that takes longer than half of `LeaseTtl` is cancelled and its rows are released.
4. Mark accepted rows sent, matching each claimed row by its sequence and the fencing token. If fewer rows are marked than were sent, the lease was lost: the relay counts `sinew.relay.lease.lost` and drops the lease.
5. Release rows the broker did not accept, which counts an attempt, and delay the shard with exponential backoff and jitter.

The relay polls: `ActivePollInterval` after a cycle that found work, `IdlePollInterval` after an idle one, and no wait after a full batch. Steps 2 to 4 of the diagram below are this cycle.

![Sequence of the durable path: the relay claims due rows under a shard lease, sends with the original message ID and marks the row sent with a fence, and a crash before the mark resends the row.](/diagrams/dur-outbox-publish-sequence.svg)

<DiagramInteractive name="dur-outbox-publish-sequence" />

### Reading the diagram

Focus on the relay lifeline. Arrow 2 claims, arrow 3 sends, arrow 4 marks. The point to take away: the send is not atomic with the mark, so a crash between them resends. The legend is the step table in the [outbox page](/concepts/outbox).

## Using it

Registration makes the relay part of the host. Run it by hand in a test with the in-memory store:

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#run-relay{csharp}

In a service, `UseHost` runs the relay, the receivers and maintenance as hosted services. See [consumer host](/guide/messaging/consumer-host).

## Configuration

| Option (`RelayOptions`, through `ConfigureRelay`) | Default | Effect |
|---|---|---|
| `Shards` | 1 | Must equal the builder `Shards` |
| `BatchSize` | 100 | Rows claimed per shard per cycle |
| `LeaseTtl` | 30 s | Lifetime of a lease and a claim. A send may take half of it |
| `BackoffInitial` | 500 ms | First delay after a failed send, doubling |
| `BackoffMax` | 30 s | Upper bound of the delay |
| `ActivePollInterval` | 50 ms | Wait after a cycle that found work |
| `IdlePollInterval` | 1 s | Wait after an idle cycle |
| `UnreadableRows` | `Block` | `Quarantine` parks a damaged row instead of blocking its shard, and gives up the order of its key |
| `MessagingHostOptions.RunRelay` | true | Run the relay in this host |
| `MessagingHostOptions.ShutdownTimeout` | 25 s | Time to finish before abort; leases are released on stop |

See the [configuration reference](/reference/configuration).

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| Transport throws | Releases the batch, counts the attempt, backs off the shard | Rows stay due | `sinew.relay.shards.backing_off` rises above 0 | Fix the broker; it recovers alone |
| Part of a batch fails | Accepts the prefix, releases the rest | Key order kept | `sinew.relay.resent` for later retries | Nothing |
| Relay crashes after send | A new owner resends after the lease lapses | At least once, same message ID | A duplicate stopped by the inbox | Nothing |
| Lease lost | Drops the lease; rows go to the new owner | No double mark | `sinew.relay.lease.lost` | Check clock skew and `LeaseTtl` if frequent |
| A claimed row cannot be read | Stops that shard only, others continue. With `UnreadableRows = Quarantine`, parks a damaged row and goes on | Other shards unaffected | `sinew.relay.rows.quarantined`, or `sinew.relay.shard.failures`, `sinew.relay.shards.failing` above 0 | Follow the [runbook](/guide/operations/outbox-runbook) |
| Host stops | Final cycle, then abort after `ShutdownTimeout` | Leases released | Clean takeover | Nothing |

## Security considerations

The relay holds the same database rights as your service and the sender rights on the broker. Give the relay identity send rights only on the destinations of your routes. Payloads of an encrypted contract stay ciphertext in the relay; the relay never needs the key.

## Limits and non-goals

Polling only. Staging transactions commit one at a time on PostgreSQL because the sequence is drawn under a lock at commit. The shard count is fixed while rows are pending. There is no circuit breaker and no per-tenant fairness. By default a row whose stored envelope cannot be read stops its shard until an operator acts; the opt-in [outbox quarantine](/guide/durability/quarantine#outbox-rows) parks it. Not verified against a real broker.

## Operations

| Signal | Name | Meaning |
|---|---|---|
| Counter | `sinew.relay.sent`, `sinew.relay.resent` | Rows accepted, rows sent after a failed attempt |
| Counter | `sinew.relay.lease.lost`, `sinew.relay.shard.failures` | Lost leases, unreadable rows |
| Counter | `sinew.relay.rows.quarantined` | Damaged rows moved to the quarantine |
| Histogram | `sinew.relay.batch.size`, `sinew.relay.send.duration`, `sinew.relay.latency` | Batch size, broker accept time, staging to accept |
| Gauge | `sinew.relay.leases.held`, `sinew.relay.shards.backing_off`, `sinew.relay.shards.failing`, `sinew.relay.cycle.age` | Relay state |
| Health check | `OutboxRelayHealthCheck` | Unhealthy when no cycle completed within the lease lifetime or a shard is blocked |

Alert when `sinew.relay.cycle.age` exceeds the lease lifetime, when `sinew.relay.shards.failing` is above 0, and when `sinew.outbox.oldest_age` grows. Names are in the [metrics reference](/reference/metrics).

## Compare and choose

| Need | Use |
|---|---|
| Send committed rows with the framework's guarantees | The relay |
| Send at once without a database write | [Direct publish](/guide/messaging/direct-publish) |
| Lower latency than polling | Not built; shorten `IdlePollInterval` |

## Related

- [Outbox and relay guide](/guide/messaging/outbox-and-relay), [outbox runbook](/guide/operations/outbox-runbook)
- [Relay design](/design/relay)
- [ADR M2](/adr/M2-outbox-ordering), [ADR M3](/adr/M3-consumer-host)

## Next steps

Read [inbox and idempotency](/concepts/inbox-and-idempotency). To run a relay against a real queue, follow [tutorial 3](/tutorials/reliable-messaging-with-the-outbox).
