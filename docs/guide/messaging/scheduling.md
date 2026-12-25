---
title: Scheduling
description: Schedule a message for later, cancel it, and send recurring messages.
type: guide
area: messaging
verified: 5457b84
---

# Scheduling

Scheduling sends a message later: a payment reminder in 24 hours, a report every morning. A scheduled message is an outbox row with a due time, so it is stored with your business data when a transaction is current, survives a restart, and is sent by the relay once it is due. Recurring schedules are stored in the message store and staged once per due time, however many instances run.

::: info Status
Built and tested, on PostgreSQL and in memory: `IMessageScheduler` (schedule at a time or after a delay, cancel), and recurring schedules with interval and cron expressions. The host runs the recurring schedules when you set `RunRecurring`; it is off by default. Native broker scheduling, operator commands, overlap and pause are not built; the last section lists them. Decisions: [ADR M5](/adr/M5-scheduling-and-idempotency).
:::

The sample is `samples/OutboxShop`, and tests run it against PostgreSQL.

## Schedule a message

Inject `IMessageScheduler`. It is registered by `AddSinewMessaging` and has the same transaction rule as `PublishAsync`: it stages into the transaction made current with `StoreTransactionAccessor.Use`, and when there is none it commits in a short transaction of its own.

<<< @/../samples/OutboxShop/Scheduling.cs#schedule-reminder{csharp}

`ScheduleAsync` takes a `TimeSpan` from now or an absolute `DateTimeOffset`, and returns a `ScheduledMessageId`. The message needs a `[Message]` contract registered with `AddContract`, like any message that leaves the process.

| Behaviour | Detail |
|---|---|
| Due time in the past | Sent as soon as the relay runs |
| Negative delay | Throws `ArgumentOutOfRangeException` |
| Clock | The `TimeProvider` in the container. A test passes a `FakeTimeProvider` and advances it |
| Tenant | The caller's tenant is stored with the message. The user identity is not |
| Precision | One relay cycle: a message can arrive late by the relay's poll delay, never early |
| No transaction current | Durable when the call returns, but not atomic with your other writes. The counter `sinew.schedule.scheduled` with tag `sinew.staging` = `own-transaction` shows it |

## Cancel

<<< @/../samples/OutboxShop/Scheduling.cs#cancel-reminder{csharp}

| Situation | Result |
|---|---|
| Waiting, not yet claimed by a relay | `true`; the message is never sent |
| Cancelled inside a transaction that has not committed | The relay already skips it. If the transaction rolls back, the message is sent as scheduled |
| Already sent, claimed by a relay, or already cancelled | `false`; nothing changes |
| Unknown ID, an ID of another tenant, or text that is not an ID | `false` |

There is no tombstone. A cancel that loses a race with the relay's claim returns `false` and the message is sent, so the receiving handler must check the state it acts on: a reminder handler checks that the order is still unpaid.

`ScheduledMessageId` is a wrapper over text. Store it as a string next to the entity it belongs to.

## Recurring messages

Register a recurring message on the builder. The schedule is `RecurringSchedule.Every(interval)` or `RecurringSchedule.Cron(text)`.

<<< @/../samples/OutboxShop/Scheduling.cs#recurring-options{csharp}

The same message instance is sent at every due time, so it carries only what is constant. A name is unique in a service, and renaming one creates a new schedule.

### Run it

Let the consumer host run the schedules (added after `1.0.0`):

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#host-recurring{csharp}

A schedule whose message has no contract, or that can never fire, fails the host start. A store without recurring support, such as one you wrote that does not implement `IRecurringTransaction`, ends the loop with an error once the store answers, and .NET then stops the host unless `BackgroundServiceExceptionBehavior` says otherwise. On stop the schedules end before the relay's last cycle, so an occurrence already staged is still sent.

Without the consumer host, or with `1.0.0`, run the scheduler yourself:

<<< @/../samples/OutboxShop/Scheduling.cs#run-recurring{csharp}

`SyncAsync` writes the definitions to the store. It creates new schedules, gives a schedule whose expression changed a new next due time, and keeps the state of an unchanged one. It refuses, at start, a message with no registered contract and a schedule that can never fire. `RunAsync` stops with that error, but when the store is down at start it logs event 301 and retries with a delay that grows to 30 seconds instead of stopping the host. It then calls `TickAsync` every `TickInterval` and logs a failed tick (event 300) instead of stopping. Each tick stages every occurrence that is due.

Run it in every instance. An occurrence is staged in the same transaction that advances the schedule, guarded by a version compare-and-set, so two instances staging the same due time end with one message. The message ID is derived from the schedule name and the due time (`RecurringScheduler.OccurrenceId`), so even a repeated staging has one ID.

### Interval and cron

`RecurringSchedule.Every(interval)` needs whole seconds, at least one. It is anchored to the Unix epoch, so the same interval fires at the same instants after a restart.

`RecurringSchedule.Cron(text)` takes five fields (minute first) or six (second first), evaluated in UTC.

| Syntax | Meaning |
|---|---|
| `*`, `5`, `1,15`, `10-20`, `*/15`, `10-50/10` | Any value, a value, a list, a range, a step |
| `JAN`-`DEC`, `SUN`-`SAT` | Month and weekday names. Sunday is `0` or `7` |
| `?` | Accepted in the day fields, same as `*` |
| Day of month and day of week both restricted | Either matching is enough (the Vixie rule). A field that starts with `*` counts as unrestricted |

| Expression | Runs |
|---|---|
| `0 */15 * * * *` | Every 15 minutes, on the minute |
| `0 0 6 * * *` | Daily at 06:00 UTC |
| `0 30 9 * * MON-FRI` | Weekdays at 09:30 UTC |
| `0 0 0 30 FEB *` | Never; `SyncAsync` refuses it |

No cron library is used. Not supported: time zones, `L`, `W` and `#`, and year fields.

### Missed runs

An occurrence is missed when the tick that finds it is later than `RecurringOptions.MissedThreshold` (one minute by default) after its due time: a deployment or an outage. A tick a few seconds late is not missed.

| Value | Behaviour |
|---|---|
| `Missed.RunOnce` (default) | One catch-up occurrence, for the latest missed due time, however many were missed |
| `Missed.Skip` | Nothing staged for the missed due times; the next due time runs |

## Time in tests

Everything reads `TimeProvider`. Register a `FakeTimeProvider`, call `SyncAsync`, advance the clock, and call `TickAsync` or run the relay. Nothing waits for real time. The tests under `tests/Sinew.Messaging.Tests/Scheduling` do this, including a restart (a second scheduler over the same store) and two schedulers ticking at once.

## What happens when something fails

Each row has an automated test, on the in-memory store, and on PostgreSQL where marked.

| Failure | Outcome |
|---|---|
| The process restarts before a scheduled message is due | The row is in the store; any relay sends it when due (PostgreSQL) |
| One process cancels what another scheduled | Works: the row is the record (PostgreSQL) |
| A transaction that scheduled a message rolls back | Nothing is stored |
| The store fails while a tick stages an occurrence | The schedule is not advanced and the occurrence stays due; the next tick stages it. The tick goes on with the other due schedules, logs event 307 and counts `sinew.recurring.runs` with outcome `failed`. A schedule that fails again is held back for a growing time, up to 30 seconds, so it neither fills the tick nor logs on every tick |
| The key provider is down when an encrypted occurrence is due | The same as a store failure: the occurrence stays due and is staged when the provider answers. The host start does not call the provider, so it does not notice a provider that is down |
| Two schedulers tick at one due time | One occurrence is staged (both stores) |
| A schedule in the store that this service no longer defines | Not fired, and not read: a tick lists only the schedules the service defines, so removed ones that stay due cannot take the places of `MaxSchedulesPerTick`. It stays stored (both stores) |

## Limits

- Not built: the `[Expires]` attribute, native broker scheduling and its hand-off window, `PublishOptions.DeliverAt`, `dotnet sinew schedule` commands, `Overlap`, pause and resume, time zones, and marking a removed schedule as orphaned.
- `IMessageScheduler` takes no `StageOptions`, so a scheduled message has no expiry. `StageOptions.ExpiresIn` and `DeliverAt` apply to messages you stage with `MessageStager`.
- Cancel after the relay claimed the row is a no-op ([above](#cancel)).
- `UseHost()` does not run the schedules unless `RunRecurring` is set. Nothing warns about schedules that no process runs.
- The page [Scheduling design](/design/scheduling) describes the design, including parts that are not built; where it differs from this page, this page is what the code does. Differences: the entry point is `IMessageScheduler`, not `dispatcher.ScheduleAsync`; the recurring registration is `builder.Recurring(name, schedule, message, missed)`, not `o.Recurring<T>(cron, overlap, missed)`; a recurring row is advanced by a version compare-and-set, not a lease.
- Schedule IDs are text, and so are message IDs. An ID that matches no row cancels nothing.

## Related

- [Publishing integration events](/guide/messaging/publishing-integration-events)
- [Idempotency receipts](/guide/durability/idempotency-receipts)
- [Scheduling design](/design/scheduling)
- [ADR M5](/adr/M5-scheduling-and-idempotency)
