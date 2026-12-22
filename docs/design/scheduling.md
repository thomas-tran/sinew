---
title: Scheduling design
description: "Design of scheduled and recurring messages: storage, claiming, cancellation and clocks."
type: design
area: messaging
verified: 5457b84
---

# Scheduling design

::: info Status
Built and tested on .NET 10 and .NET 11, in memory and on PostgreSQL (recurring schedules need a store whose transaction implements `IRecurringTransaction`: the in-memory and the PostgreSQL store; the EF Core store has none): `IMessageScheduler` with `ScheduleAsync` (a time or a delay) and `CancelScheduledAsync` (before the relay claims the row), expiry counted from the due time (`StageOptions.ExpiresIn`, refused by the receiver as `Expired`), and recurring schedules (interval and cron, `Missed.RunOnce` and `Missed.Skip`), advanced by a version compare-and-set in the staging transaction. Verified against: unit tests, the store conformance kit and PostgreSQL 17.6. Differences from the earlier design: the entry point is `IMessageScheduler`, not `IDispatcher`; scheduled rows live in the outbox, not in a separate table; the cron dialect is the one in the [scheduling guide](/guide/messaging/scheduling); cancel after the claim is a no-op with no tombstone. Not built: promotion buckets, native broker hand-off, the cancellation tombstone, the `[Expires]` attribute, `Overlap`, pause, resume, trigger, time zones, `RunAll`, the clock skew guard, delivery-time retries (`ThenSchedule`), the `sinew schedule` commands and every `Sinew:Scheduling:*` key. The consumer host runs the recurring scheduler when `MessagingHostOptions.RunRecurring` is set (default off). Sections that describe unbuilt parts are marked "Not built". Decisions: [ADR M5](/adr/M5-scheduling-and-idempotency).
:::

A scheduled message is an outbox row with a due time, so scheduling and cancelling commit atomically with business data. A recurring message is staged once per due time across the cluster. This page covers storage, cancellation, recurring schedules and clocks, and records the parts of the design that are not built.

## Responsibilities

Built:

- Store scheduled messages durably in the service's database, in the caller's unit of work.
- Cancel a scheduled message with documented guarantees.
- Stage recurring messages once per occurrence across the cluster, with a missed-run policy.
- Behave deterministically under test with a controllable clock (`TimeProvider`).

Not built: promoting due rows in bursts without thundering herds, handing the final hop to native broker scheduling, overlap policy for recurring messages.

## Non-goals

- A general job scheduler (no job graphs, dependencies or UI). Use a workflow engine for that.
- Sub-second timing precision. A message is not sent before its due time and is sent at the relay's next cycle after it (50 ms to 1 s with the default poll intervals when the relay is running).
- Calendars and business-day rules. Handlers can skip occurrences on holidays.

## Context

Scheduling lives in the message store and the [relay](/design/relay). Saga timeouts are scheduled messages ([sagas](/design/sagas)). Delivery-time retries through the broker (`ThenSchedule`) are not built. User-facing usage is in [scheduling](/guide/messaging/scheduling). Physical tables are in [message store schema](/design/message-store-schema).

## Data structures and contracts

Built, in `Sinew.Messaging`:

- `IMessageScheduler.ScheduleAsync<T>(message, delay | at, ct)` returns a `ScheduledMessageId`. `CancelScheduledAsync(id, ct)` returns whether the row was removed. The scheduler is resolved from the scope, not from `IDispatcher`, because adding a member to `IDispatcher` would break its implementers.
- `ScheduledMessageId` wraps the message ID as text. It carries no store identity.
- `RecurringSchedule.Every(interval)` and `RecurringSchedule.Cron(expression)`; `Missed { RunOnce, Skip }`; `SinewMessagingBuilder.Recurring<T>(name, schedule, message, missed)`; `RecurringOptions` and `RecurringScheduler` (`SyncAsync`, `TickAsync`, `RunAsync`, `OccurrenceId`).

Not built: `Overlap { Skip, Allow }`, `Missed.RunAll`, and a store identity inside `ScheduledMessageId`.

### Scheduled rows

A scheduled message is an ordinary outbox row whose `due_at` is in the future. The relay claims only rows with `due_at <= now`, so no promotion step exists. The shard comes from the ordering key, as for any row. The columns are the outbox columns ([relay](/design/relay#outbox-row)).

Not built: keeping not-yet-due rows in a separate `scheduled` table with a `due_bucket` and a `kind` (`User`, `Retry`, `SagaTimeout`, `Recurring`), so that a message scheduled 30 days ahead would not pin an outbox partition. The outbox is not partitioned, so the problem does not arise yet.

### Recurring schedules

The `recurring` table exists in the PostgreSQL store only (the in-memory store keeps the same record in memory):

| Column | Meaning |
|---|---|
| `name` | Primary key. The schedule name, unique per service |
| `schedule` | The `RecurringSchedule.Text`, for example `cron 0 */15 * * * *` or `every 900s` |
| `next_due` | Next occurrence |
| `last_fired_due` | Due time of the last occurrence staged |
| `version` | Compare-and-set guard |

Not built: `time_zone`, `in_flight_due`, `in_flight_since` and `paused`.

## Algorithms

### Scheduling

Built:

1. `ScheduleAsync(message, delay | at)` resolves the route, ordering key and topic as `PublishAsync` does, serializes once, and stages an outbox row with `due_at = at`, or `now + delay` from the `TimeProvider`. A negative delay throws. The caller's tenant is stored; the user identity is not.
2. The row is staged in the current store transaction. With no current transaction, the call commits its own.
3. The relay sends the row when `due_at` has passed.

Not built: an inline threshold that treats short delays differently. Every row takes the same path.

### Promotion

Not built. The design promoted due rows from a `scheduled` table into the outbox in batches, per shard, under the relay's shard lease, so that keyed scheduled messages entered the key's order at promotion time:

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

What is built differs in one way that matters for ordering: a scheduled row gets its `sequence` when its staging transaction commits, as any row does, not when it becomes due. The relay claims only due rows, in `sequence` order. A row of the same key that was staged later but is already due is therefore sent while the scheduled row waits for its time. The per-key order that the [relay](/design/relay#ordering-guarantees) guarantees holds among rows that are due together, not between a scheduled message and a later message for the same key.

### Cancellation semantics

Built. `CancelScheduledAsync(id)` runs in the caller's current store transaction (or its own) and matches only the caller's tenant. In the store it is `CancelStagedAsync`, which on PostgreSQL is:

```sql
DELETE FROM outbox WHERE message_id = @message_id AND tenant = @tenant AND status = 0 AND claim_fence IS NULL
```

| Situation | Result |
|---|---|
| Not yet claimed by a relay | `true`; the row is deleted and the message is never sent |
| Already claimed, sent, or cancelled; unknown ID; another tenant's ID | `false`; nothing changes. A claimed message is delivered |

The cancel commits or rolls back with the current transaction, so it is atomic with business data only when that transaction uses the store that holds the row. A cancel that loses a race with the relay's claim returns `false` and the message is sent, so the receiving handler must check the state it acts on: in the e-commerce scenario, a reminder handler checks that the order is still unpaid. Across services, the owner of the schedule cancels it.

The counter `sinew.schedule.cancelled` carries the tag `sinew.result` with the value `cancelled` or `not-cancellable`.

Not built: the cancellation tombstone `(tenant, message_id, cancelled_at)`, the check of it in the consumer host for envelopes marked `scheduled_message`, and the error that names two stores when an ID belongs to another store. The design guaranteed cancellation after the send for handlers in the same service; the built behaviour does not.

### Native broker hand-off

Not built. The design promoted rows early and let the broker hold them until the exact time:

| Transport | Native mechanism | Hand-off horizon |
|---|---|---|
| Azure Service Bus | Scheduled messages (`ScheduledEnqueueTime`) | `Scheduling:HandoffHorizon` (1 min) |
| Amazon SQS, standard queues | `DelaySeconds`, at most 15 min | `min(HandoffHorizon, 15 min)` |
| Amazon SQS, FIFO queues | Queue-level delay only | None; store holds until due |
| RabbitMQ 4.4+ quorum queues | Native delayed messages | `HandoffHorizon` |
| Kafka, Event Hubs, Pub/Sub | None | None; store holds until due |

The horizon would be `min(Scheduling:HandoffHorizon, Capabilities.MaxDelay)` when `NativeDelayedDelivery` is true, otherwise 0. Parts exist: the capability flags `NativeDelayedDelivery` and `MaxDelay` are in the transport contract, `OutgoingEnvelope.DeliverAt` is read by the Service Bus and Storage Queues senders, and the Storage Queues sender refuses a delay above 7 days. The relay always sends with `DeliverAt` unset, because it claims only due rows, so no native scheduling is used. Only the Azure Service Bus and Azure Storage Queues transports are built; the SQS, RabbitMQ, Kafka, Event Hubs and Pub/Sub rows are design only.

### Retries and timeouts

- Saga timeouts are built as scheduled messages: the saga stages a `SagaTimeout` message with `DeliverAt = now + timeout` and the saga's timeout generation, and cancels the previous one with `CancelStagedAsync`. When the cancel comes too late, the generation check discards the stale timeout ([sagas](/design/sagas)). They are ordinary outbox rows, not a `SagaTimeout` kind.
- Not built: `ThenSchedule(n, backoff)` with `Retry` rows in the consumer's own store, polled by the consumer host instance that owns the partition. Retries of a failed delivery do not use stored rows ([consumer host](/design/consumer-host)).

### Expiry and scheduling

Built: `StageOptions.ExpiresIn` sets the envelope's `expiresat` to the due time plus `ExpiresIn`, so expiry counts from the due time, not from the scheduling time. Otherwise every message scheduled further ahead than the expiry would expire on arrival. The receiver refuses a message whose `expiresat` has passed, with the reject reason `Expired` (the time comes from the receiver's clock). Not built: the `[Expires]` attribute.

### Recurring messages

Built.

**Definition sync.** `SyncAsync` runs once at start. For each definition it checks that the message has a registered contract and that the schedule can come due (a schedule that names no date, such as 30 February, is refused), then upserts the row. A new row gets `next_due` from the first occurrence after now. A row whose `schedule` text changed is replaced and gets a new `next_due`. An unchanged row keeps its state, so a restart does not move or repeat an occurrence. A schedule no longer in code stays stored and is not fired; a tick lists only the names the service defines, so removed schedules cannot fill the page of `MaxSchedulesPerTick`.

**Cron.** Five fields (minute first) or six (second first), in UTC; `*`, lists, ranges, steps, month and weekday names; Sunday is 0 or 7; when both day fields are restricted, either matching is enough. An invalid expression throws `FormatException` naming the field. Not built: time zones, and the `L`, `W` and `#` modifiers. An interval is a whole number of seconds, at least one, anchored to the Unix epoch.

**Firing.** There is no lease. Every instance may run a scheduler:

```text
every TickInterval (1 s):
  rows = due schedules of this service (next_due <= now), at most MaxSchedulesPerTick
  for each row:
    fireDue = the latest due time not after now, walking forward from next_due
    nextDue = first due time after now
    late    = now - row.next_due > MissedThreshold (1 min)
    skip    = late and Missed.Skip
    in one transaction:
       UPDATE recurring SET next_due = @next, last_fired_due = @fired, version = version + 1
       WHERE name = @name AND version = @expected        -- 0 rows: another instance won, stage nothing
       unless skip: INSERT outbox row, message_id = OccurrenceId(name, fireDue)
```

- The compare-and-set on `version` means an occurrence is staged once even if several instances tick at once.
- `OccurrenceId` is the text of a version 7 GUID whose timestamp is the due time and whose remaining bits come from a SHA-256 hash of the schedule name. It is deterministic, so even a duplicate staging would be dropped by consumer dedupe. It does not include the tenant.
- A schedule whose staging throws stays due, is counted as `failed` and logged (event 307), and the next tick retries it. A failed tick is logged (event 300).
- With `Missed.RunOnce` (the default), one catch-up occurrence is staged for the latest missed due time, however many were missed. With `Missed.Skip`, nothing is staged for a late occurrence.
- A schedule that never comes due again is parked at 9999-01-01 instead of being deleted.

Recurring schedules are per service, not per tenant, and the occurrence is staged without a tenant.

Not built: `Missed.RunAll` and its `MaxCatchUp`, the overlap policy and its `in_flight_due` tracking, pause, resume and trigger-now, orphan marking and the `dotnet sinew schedule list|cancel` commands, fan-out to every tenant with `dispatcher.ForTenant(id)`, and a lease `recurring:{database}`.

### Clocks and skew

Built: every due-time decision uses the `TimeProvider` the store and scheduler were given. The stores receive the current time as a parameter and do not call the database clock, so there is one time source per decision and tests are deterministic. All stored times are UTC.

The offset to the database clock is measured and reported ([failure behaviour](/guide/operations/failure-behaviour#how-skew-is-detected)). Not built: the guard that acts on it. The design measured the offset to the database clock every 60 seconds and, above `Clock:MaxSkew` (2 s), logged an error and stopped taking relay and recurring leases. Without it, a host whose clock differs from other hosts' sends a message early or late by that difference.

### Time in tests

Built: register a `FakeTimeProvider`, call `SyncAsync`, advance the clock, and call `TickAsync` or run the relay. Nothing waits for real time. The tests under `tests/Sinew.Messaging.Tests/Scheduling` do this, including a restart and two schedulers ticking at once.

Not built: `host.Time.Advance` on the test host, `host.Scheduled<T>()` and `FakeDispatcher.Scheduled`.

## Concurrency and failure analysis

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Relay crashes after claiming a scheduled row | Claim and lease expire | Another relay resends with the same ID | No loss; one ID per message |
| Cancel races with the relay's claim | Both change the same row in transactions | Whichever commits first wins; a cancel that loses returns `false` | A cancel committed before the claim always wins |
| Cancel after a cross-service send | None possible | The handler checks business state | Documented best effort |
| Two recurring schedulers | Version compare-and-set | The second update affects 0 rows; nothing is staged | One staging per occurrence |
| Scheduler down during due times | `next_due` in the past | Missed policy | Predictable catch-up |
| Store fails while staging an occurrence | Exception in the tick | The schedule is not advanced; the next tick retries | No lost occurrence |
| Saga completes after its timeout was claimed | Generation check | Timeout discarded | No action on finished sagas |

Not built: the rows for a long-running recurring handler (overlap policy), clock skew between instances (skew guard), a burst of due messages (batched promotion and native spreading) and a crash between promotion and send.

## Performance considerations

- Scheduling is one outbox insert. A due row is claimed through the same partial index as any outbox row (`outbox_ready`).
- A tick reads at most `MaxSchedulesPerTick` rows and runs one transaction per due schedule.
- Recurring evaluation is O(due schedules) per tick. No measurements are recorded for scheduling.
- Not built: promotion range scans on `(shard, due_bucket, due_at)`.

## Configuration

Built: `RecurringOptions`, set with `SinewMessagingBuilder.ConfigureRecurring`. Scheduled messages have no options.

| Option | Default | Notes |
|---|---|---|
| `TickInterval` | 1 s | Wait between ticks in `RunAsync` |
| `MissedThreshold` | 1 min | A tick later than this after the due time finds a missed occurrence |
| `MaxSchedulesPerTick` | 100 | Due schedules handled per tick |

Not built: the keys `Sinew:Scheduling:BucketWidth`, `PromotionInterval`, `InlineThreshold`, `HandoffHorizon`, `RecurringTick`, `MissedThreshold`, `MaxCatchUp`, `OverlapStaleAfter` and `Sinew:Clock:MaxSkew`. No scheduling setting is read from configuration keys.

## Observability

Built:

| Metric | Type | Meaning |
|---|---|---|
| `sinew.schedule.scheduled` | Counter | Messages scheduled, tag `sinew.staging`: `transaction` (joined the current one) or `own-transaction`. Counted at staging, so a rolled-back transaction still counted |
| `sinew.schedule.cancelled` | Counter | Cancel calls, tag `sinew.result`: `cancelled` or `not-cancellable` |
| `sinew.recurring.runs` | Counter | Occurrences handled, tags `sinew.recurring` (the name) and `outcome`: `run`, `missed`, `skipped` or `failed` |

Logs: event 300 (a tick failed) and 307 (one schedule could not stage its occurrence).

Not built: `sinew.schedule.pending`, `sinew.schedule.lateness`, `sinew.schedule.promoted`, `sinew.recurring.fired`, `sinew.recurring.skipped`, and audit records of pause, resume, trigger and orphaning.

## Testing

Built, in `tests/Sinew.Messaging.Tests/Scheduling` (`MessageSchedulerTests`, `RecurringScheduleTests`, `RecurringSchedulerTests`): scheduling and cancel, the cron and interval parser and next-due search, restart, two schedulers at once, missed runs and failed staging. The store conformance kit has cancel-before-claim cases (CK-S11) and recurring-store cases (`RecurringStoreConformanceTests`); see [testing strategy](/design/testing-strategy).

Not built: the property-based cron test against random expressions and DST transitions, transport conformance for native delay accuracy (CK-T12), and the simulation of two schedulers with skewed clocks.

## Open questions

- Support for `L`, `W` and `#` cron modifiers.
- Whether the hand-off horizon should be set per route rather than per transport.
- Whether cross-service cancellation should use broker-side cancellation where it exists (Service Bus sequence numbers), which would need the sender to return broker identifiers.
- Whether the recurring scheduler should start with `UseHost()`.
