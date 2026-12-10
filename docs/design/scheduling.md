---
title: Scheduling design
description: "Design of scheduled and recurring messages: storage, claiming, cancellation and clocks."
type: design
area: messaging
verified: af13b92
---

# Scheduling design

::: info Status
`ScheduleAsync`, cancel before the claim, and recurring schedules (interval and cron, `Missed.RunOnce` and `Missed.Skip`) are built, with differences from this design: the entry point is `IMessageScheduler`, not `IDispatcher`; recurring rows are advanced by a version compare-and-set in the staging transaction, not a lease; the cron dialect is the one on the [scheduling guide](/guide/messaging/scheduling); cancel after the claim is a no-op with no tombstone. Not built: promotion buckets, native broker hand-off, the cancellation marker, expiry, `Overlap`, pause, resume, trigger, time zones, and the `sinew schedule` commands. Decisions: [ADR M5](/adr/M5-scheduling-and-idempotency).
:::

Scheduled messages are outbox rows with a due time, so scheduling and cancelling commit atomically with business data. Recurring messages fire once per due time across the cluster. Native broker scheduling is used for the final hop when the transport supports it. This page covers storage, promotion, cancellation, native hand-off, recurring schedules, clocks and testing.

## Responsibilities

- Store scheduled messages durably in the service's database, in the caller's unit of work.
- Promote due messages into the relay's send stream, efficiently and without thundering herds.
- Cancel scheduled messages with clear, documented guarantees.
- Hand the final hop to native broker scheduling when it helps.
- Fire recurring messages exactly once per occurrence cluster-wide, with overlap and missed-run policies.
- Behave deterministically under test with a controllable clock.

## Non-goals

- A general job scheduler (no job graphs, dependencies or UI). Use a workflow engine for that.
- Sub-second timing precision. The design target is "not before the due time, typically within about 1 s after it".
- Calendars and business-day rules. Handlers can skip occurrences on holidays.

## Context

Scheduling lives in the message store and the [relay](/design/relay); delivery-time retries (`ThenSchedule`) reuse it from the [consumer host](/design/consumer-host); saga timeouts are scheduled messages ([sagas](/design/sagas)). User-facing usage is in [scheduling](/guide/messaging/scheduling). Physical tables are in [message store schema](/design/message-store-schema).

## Data structures and contracts

```csharp
ScheduledMessageId reminder = await dispatcher.ScheduleAsync(new SendCartReminder(cartId), TimeSpan.FromHours(1), ct);
await dispatcher.CancelScheduledAsync(reminderId, ct);   // atomic only with the store that holds the scheduled row
o.Recurring<RebuildBestSellers>("0 */15 * * * *", overlap: Overlap.Skip, missed: Missed.RunOnce);
```

`ScheduledMessageId` wraps the message's UUIDv7 `MessageId`, assigned when the message is scheduled, plus the identity of the message store that holds the row (an opaque store ID; added by this design). Added enum members for review: `Overlap { Skip, Allow }` and `Missed { Skip, RunOnce, RunAll }`.

### Scheduled rows (logical)

Logically every scheduled message is an outbox row with `due_at`. Rows that are not yet due are kept apart from the hot outbox so that a message scheduled 30 days ahead does not pin an outbox partition and block partition-drop cleanup.

| Column | Meaning |
|---|---|
| `message_id` | UUIDv7; also the `ScheduledMessageId` |
| `tenant_id`, `shard` | As for outbox rows; the shard comes from the ordering key |
| `due_at` | UTC due time |
| `due_bucket` | `floor(due_at / Scheduling:BucketWidth)`; indexed with `(shard, due_bucket, due_at)` |
| `destination`, `topic`, `ordering_key`, `envelope`, `payload` | As staged |
| `kind` | `User`, `Retry`, `SagaTimeout`, `Recurring` |

### Recurring schedules (logical)

| Column | Meaning |
|---|---|
| `name` | Schedule name (message type name by default) |
| `cron`, `time_zone` | Expression and IANA time zone (default UTC) |
| `next_due` | Next occurrence |
| `last_fired_due` | Last occurrence staged |
| `in_flight_due`, `in_flight_since` | Occurrence staged but not yet handled (for overlap) |
| `paused` | Operator pause |
| `version` | Compare-and-set guard |

## Algorithms

### Scheduling

1. `ScheduleAsync(message, delay | at)` resolves the route, ordering key and topic exactly as `PublishAsync` does, serializes once, and inserts a scheduled row in the current unit of work. Outside a unit of work it commits its own transaction.
2. `due_at = at`, or `now + delay` using the host's `TimeProvider`.
3. If `due_at ≤ now + Scheduling:InlineThreshold` (1 s), the row goes straight into the outbox with `due_at` set; the relay sends it when due.

### Promotion

The relay shard owner promotes its own shard's due rows, so keyed scheduled messages enter the key's order under the same lease:

```text
every Scheduling:PromotionInterval (1 s), per owned shard:
  h = handoff horizon for the destination (0 when no native scheduling, see below)
  rows = SELECT ... FROM scheduled
         WHERE shard = @s AND kind <> 'Retry' AND due_bucket <= bucket(now + h) AND due_at <= now + h
         ORDER BY due_at LIMIT @batch FOR UPDATE SKIP LOCKED
  in one transaction:
     INSERT INTO outbox (same message_id, new seq, deliver_at = due_at when h > 0)
     DELETE FROM scheduled WHERE message_id IN rows
  signal the shard worker
```

- A keyed scheduled message takes its place in the key's order at promotion time: it is ordered after messages for the same key staged before promotion.
- Promotion keeps the `message_id`, so a crash between promotion and send cannot produce two different IDs.
- Bursts (a million cart reminders due in the same minute) are promoted in batches of `Relay:BatchSize`; with native hand-off they are spread over the horizon instead of being sent at the same instant.

### Cancellation semantics

`CancelScheduledAsync(id)` runs in the caller's unit of work and is idempotent. It is atomic with business data only when the current unit of work uses the store that holds the scheduled row: in a single service, or in a modular monolith whose modules share a message store. If `id` names a different store, the call fails with an error naming both stores instead of silently doing nothing. Across services the owner cancels: in the e-commerce scenario Cart schedules `SendCartReminder`, and Cart (not Orders) cancels it when it consumes `OrderPlaced`; the reminder handler also checks the cart's state before sending.

In the holding store:

1. `DELETE FROM scheduled WHERE tenant_id = @t AND message_id = @id`.
2. If nothing was deleted: `DELETE FROM outbox WHERE tenant_id = @t AND message_id = @id AND status = 'ready' AND claim_fence IS NULL` (promoted but not yet claimed).
3. Always: insert a cancellation tombstone `(tenant_id, message_id, cancelled_at)` with the dedupe retention.

Guarantees:

| When the cancellation commits | Outcome |
|---|---|
| Before promotion | Guaranteed: the message is never sent |
| After promotion, before the relay claims it | Guaranteed: the outbox row is deleted |
| After it is sent, handler in the **same service** (same store) | Guaranteed: the consumer host checks the tombstone inside the handler transaction for envelopes marked `scheduled_message`, and skips the handler |
| After it is sent, handler in **another service** | Best effort: not guaranteed. The handler should check business state (for example, the reminder handler checks that the cart is still open) |

Cancelling an unknown or already-handled ID does nothing. The `sinew.schedule.cancelled` metric is tagged with which row above applied.

### Native broker hand-off

The final hop can use broker scheduling, so the store promotes early and the broker delivers at the exact time.

| Transport | Native mechanism | Hand-off horizon |
|---|---|---|
| Azure Service Bus | Scheduled messages (`ScheduledEnqueueTime`) | `Scheduling:HandoffHorizon` (1 min) |
| Amazon SQS, standard queues | `DelaySeconds`, at most 15 min | `min(HandoffHorizon, 15 min)` |
| Amazon SQS, FIFO queues | Queue-level delay only | None; store holds until due |
| RabbitMQ 4.4+ quorum queues | Native delayed messages | `HandoffHorizon` |
| Kafka, Event Hubs, Pub/Sub | None | None; store holds until due |

The horizon is `min(Scheduling:HandoffHorizon, Capabilities.MaxDelay)` when `NativeDelayedDelivery` is true, otherwise 0. A longer horizon reduces database polling and smooths bursts, but widens the window where cancellation is only best effort for cross-service messages. The 1-minute default keeps that window small.

### Retries and timeouts

- `ThenSchedule(n, backoff)` writes a `Retry` row to the consumer's own store with the original envelope, the subscription, the partition or shard, and an incremented `attempt` extension. Retry rows are never promoted to the outbox. The consumer host instance that owns the subscription's partition or shard polls its own due retry rows and runs them, so ordered keys stay parked behind them and nothing goes back through the broker ([consumer host](/design/consumer-host)). Unordered subscriptions claim due retry rows with `SKIP LOCKED` from any instance.
- Saga timeouts are `SagaTimeout` rows on the saga's durable-local route.
- Backoff jitter is applied when the row is written: full jitter between `0.5 × delay` and `delay` by default (`Backoff.WithJitter()`).

### Expiry and scheduling

For a message type with `[Expires(Seconds = n)]`, expiry counts from the due time, not from the scheduling time. Otherwise every message scheduled further ahead than `n` seconds would expire on arrival.

### Recurring messages

**Definition sync.** At startup, definitions from code are upserted into the recurring table. A changed cron expression or time zone recomputes `next_due`. A definition removed from code is marked orphaned and stops firing; its row stays for audit.

**Cron parsing.**
- Six fields with seconds first (`0 */15 * * * *`) or five fields without seconds.
- `*`, lists (`,`), ranges (`-`), steps (`/`), and month and weekday names.
- Expressions are validated at startup; an invalid expression fails startup with the field and position.
- Time zone: UTC by default, or an IANA zone. A local time that does not exist (spring forward) runs at the first valid instant after it; an ambiguous local time (fall back) runs once, at its first occurrence.

**Firing.** One instance per database holds the lease `recurring:{database}`:

```text
every Scheduling:RecurringTick (1 s):
  for each schedule where next_due <= now and not paused:
    due = occurrences in (last_fired_due, now] per cron
    apply missed policy:
      Skip:    fire nothing for past occurrences; advance next_due past now
      RunOnce: fire one occurrence (the latest due) and advance
      RunAll:  fire each, up to Scheduling:MaxCatchUp (100)
    apply overlap policy (when in_flight_due is set and younger than OverlapStaleAfter):
      Skip:  do not fire; count recurring.skipped{reason=overlap}
      Allow: fire anyway
    in one transaction:
      UPDATE recurring SET next_due = @next, last_fired_due = @due, in_flight_due = @due,
             in_flight_since = @now, version = version + 1
      WHERE name = @name AND version = @version
      INSERT outbox row, message_id = OccurrenceId(tenant, name, due)
```

- The compare-and-set on `version` means an occurrence is staged once even if two instances briefly both think they hold the lease.
- `OccurrenceId` is a UUIDv7 whose timestamp is the due time and whose remaining bits come from a hash of tenant and schedule name. It is deterministic, so even a duplicate staging would be dropped by consumer dedupe, and it keeps index locality.
- "Missed" means the scheduler was not running at the due time (deployment, outage) by more than `Scheduling:MissedThreshold` (1 min).

**Overlap tracking.** The handler's transaction clears `in_flight_due` (`UPDATE ... SET in_flight_due = NULL WHERE name = @name AND in_flight_due = @due`). Quarantine and `Discard` clear it too. An `in_flight_due` older than `Scheduling:OverlapStaleAfter` (1 h) is treated as abandoned: an alert fires and the next occurrence is allowed.

**Operations.** Pause, resume and trigger-now go through an audited, access-controlled API. `dotnet sinew schedule list|cancel` lists and cancels scheduled and recurring items. Trigger-now stages an extra occurrence with `OccurrenceId(tenant, name, now)` and respects the overlap policy unless forced.

Recurring schedules are per service, not per tenant. A job that must run for every tenant fans out in its handler with `dispatcher.ForTenant(id)` as a `System` caller.

### Clocks and skew

- Every due-time decision uses the host's `TimeProvider`. Store queries receive `@now` as a parameter instead of calling the database clock, which keeps one time source per decision and makes tests deterministic.
- All stored times are UTC.
- Skew guard: every 60 s the host measures its offset to the database clock (round-trip midpoint). Above `Clock:MaxSkew` (2 s) it logs an error, stops acquiring relay and recurring leases, and releases those it holds after finishing in-flight work. Leases have a 30 s TTL, far above the tolerated skew.
- Precision guarantee: a message is not delivered before `due_at − MaxSkew` and is normally delivered within `PromotionInterval` plus relay latency after it. Native hand-off uses the broker's clock for the last hop.

### Time in tests

- The test host injects a fake `TimeProvider`. `host.Time.Advance(TimeSpan.FromHours(1))` moves time and runs the promotion and recurring ticks synchronously, so the cart reminder fires deterministically.
- `host.Scheduled<SendCartReminder>()` lists pending scheduled messages; `FakeDispatcher.Scheduled` records them in unit tests.
- The deterministic simulator uses the same virtual clock and can inject skew between simulated instances.

## Concurrency and failure analysis

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Crash between promotion and send | Relay lease expiry | Row resent with the same ID | No loss; one ID per message |
| Cancel races with promotion | Both run in transactions on the same rows | Whichever commits first wins; cancel then deletes the outbox row if unclaimed | Cancel before send always wins |
| Cancel after cross-service send | None possible | Handler checks business state | Documented best effort |
| Two recurring schedulers | Version compare-and-set | Second update affects 0 rows; no staging | One staging per occurrence |
| Scheduler down during due times | `next_due` in the past | Missed policy | Predictable catch-up |
| Long-running recurring handler | `in_flight_due` set | Overlap policy; stale after 1 h | No unbounded pile-up |
| Clock skew between instances | Skew guard | Instance stops owning time-based leases | No early firing beyond `MaxSkew` |
| Burst of due messages | Backlog of due rows | Batched promotion; native spreading | Bounded load on the database |
| Saga completes after its timeout was promoted | Stale-timeout check | Timeout discarded | No action on finished sagas |

## Performance considerations

- Promotion is an index range scan on `(shard, due_bucket, due_at)`; buckets keep the scanned range small even with millions of future rows.
- One insert plus one delete per scheduled message at promotion, batched.
- Far-future rows do not live in the outbox, so outbox partitions can be dropped on schedule.
- Recurring evaluation is O(schedules) per tick; schedules are few (tens to hundreds per service).

## Configuration

| Key (`Sinew:Scheduling:*`) | Default | Notes |
|---|---|---|
| `BucketWidth` | 1 min | |
| `PromotionInterval` | 1 s | |
| `InlineThreshold` | 1 s | Shorter delays go straight to the outbox |
| `HandoffHorizon` | 1 min | Capped by the transport's `MaxDelay` |
| `RecurringTick` | 1 s | |
| `MissedThreshold` | 1 min | |
| `MaxCatchUp` | 100 | For `Missed.RunAll` |
| `OverlapStaleAfter` | 1 h | |
| `Clock:MaxSkew` (under `Sinew:`) | 2 s | |

## Observability

| Metric | Type | Meaning |
|---|---|---|
| `sinew.schedule.pending` | Gauge | Scheduled rows not yet due |
| `sinew.schedule.lateness` | Histogram | Delivery time minus `due_at` |
| `sinew.schedule.promoted` | Counter | |
| `sinew.schedule.cancelled` | Counter | Tag `stage`: scheduled, outbox, tombstone, unknown |
| `sinew.recurring.fired` | Counter | Tag `name` |
| `sinew.recurring.skipped` | Counter | Tag `name`, `reason`: overlap, missed, paused |
| `sinew.clock.skew` | Gauge | Offset to the database clock |

Recurring pause, resume, trigger and orphaning are audited.

## Testing

- **Unit and property-based:** cron parser against a reference table of expressions and DST transitions; for random expressions, every computed occurrence matches the expression and occurrences are strictly increasing.
- **Store conformance** case CK-S11: due and cancel atomic with business data; cancel racing promotion ([testing strategy](/design/testing-strategy)).
- **Transport conformance** case CK-T12: native delay accuracy and fallback above `MaxDelay`.
- **Simulation:** two schedulers with skewed clocks and lease handover at occurrence boundaries; invariant: each occurrence staged once, none earlier than `due − MaxSkew`.

## Open questions

- Support for `L`, `W` and `#` cron modifiers.
- Whether the hand-off horizon should be set per route rather than per transport.
- Whether cross-service cancellation should use broker-side cancellation where it exists (Service Bus sequence numbers), which would need the sender to return broker identifiers.
