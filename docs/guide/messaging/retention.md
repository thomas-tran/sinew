---
title: Retention
description: Delete old outbox, inbox, receipt and quarantine rows in small batches.
type: guide
area: messaging
verified: 5457b84
---

# Retention

A message store keeps every outbox row, inbox record and quarantine record until something deletes it. Retention is that something: a loop in the consumer host that deletes in small batches, never inside the inbox dedupe window, and counts what it deleted. It is off until you turn it on, and then only the kinds you set are deleted.

::: info Status
Built for the in-memory, PostgreSQL and EF Core (SQL Server and PostgreSQL) stores, with a conformance kit each store passes. Run against real PostgreSQL in Docker and a SQL Server LocalDB, not against a production-sized table. Not built: partitioned tables as an alternative to deleting, a retention window per tenant or per consumer, and a cap on how long one cycle may run in wall-clock time. Decisions: [ADR M14](/adr/M14-retention-and-receiver-supervision), accepted on 2026-12-07.
:::

## What is deleted

| Kind | Deleted when | Setting | Default |
|---|---|---|---|
| Sent outbox rows | The relay marked the row sent more than the age ago. A row not sent is never deleted | `SentOutbox` | Kept |
| Inbox records | The message was first handled more than the window ago | `Inbox` | Kept |
| Resolved quarantine records | Replayed or discarded more than the age ago. An active record is never deleted | `ResolvedQuarantine` | Kept |
| Idempotency receipts | Past their retention | `ExpiredReceipts` | Deleted |

Receipts are the one default that deletes. A claim already ignores an expired receipt, so deleting it recovers space and changes no behaviour. The EF Core store keeps no receipts, so there is nothing to delete there.

<<< @/../samples/DocSamples/Retention.cs#retention-enable{csharp}

Retention runs where maintenance runs: turn `RunMaintenance` off on an instance and it does not delete. Several instances may run it together. Each statement skips rows another has locked, so two instances take different rows and no row is deleted twice.

## Settings

<<< @/../samples/DocSamples/Retention.cs#retention-settings{csharp}

Each cycle runs delete statements of at most `BatchSize` rows and stops a kind after `MaxBatchesPerCycle` statements, or at the first short batch. A backlog of a million rows is worked off over many cycles. At the defaults one cycle deletes at most 10,000 rows per kind, every five minutes. A kind that throws (a deadlock, a store outage) is counted and logged, and the other kinds still run.

An age is compared with the clock of the store, which is the clock the host gives the store. A row is deleted only when it is strictly older than the age, so a row exactly at the age is kept.

## The inbox window

The inbox is how a consumer recognises a redelivered message. Delete a record and the next delivery of that message is handled again. So the window is a promise: for this long after a message was first handled, a duplicate is not handled twice.

Set it longer than the longest time the same message can arrive again:

- the redelivery horizon of the broker, which for most queues is the message time to live;
- plus the longest outage of the relay you accept, because a relay that crashed after sending resends the row when it recovers;
- plus a margin.

The shortest window accepted is one hour, and `AddSinewMessaging` refuses a shorter one. One hour is not a recommendation. A lock timeout redelivers within minutes, so anything under an hour would delete records that are still protecting you. In practice use days.

Deletion counts from when the record was **created**, not from the last delivery. A message redelivered every day for a week still loses its record at the window.

The conformance kit tests that a record inside the window survives any number of cycles, and that after the window a redelivery is recorded again.

Replay of a quarantined message goes through the inbox. If the message was handled and then its record was deleted, a replay handles it again. Replay before the window passes when the handler is not idempotent.

On SQL Server the inbox delete can wait for a transaction that is recording an adjacent key, because the duplicate check takes a key-range lock. It waits, then deletes; it does not fail or delete a record the transaction needs. A cycle that waits that long is slow, not wrong.

## Metrics

| Metric | Attributes | Meaning |
|---|---|---|
| `sinew.retention.deleted` | `sinew.kind`: `outbox`, `inbox`, `quarantine`, `receipt` | Rows deleted, counted per batch |
| `sinew.retention.failures` | `sinew.kind` | A kind threw. The next interval tries again |

Alert on failures rising, and on `sinew.outbox.backlog` not falling.

## Upgrading a PostgreSQL database

The schema version stays at 3. The schema script adds what retention needs with guarded statements: `outbox.sent_at`, `quarantine.resolved_by` and `quarantine.resolution_note`, and three indexes. Run `PostgreSqlSchema.EnsureAsync` (the host does at start) and an existing database has them. No downgrade script exists.

An outbox row sent before `sent_at` existed has no send time. Retention counts such a row from its `due_at`, which is earlier than the send, so it is deleted slightly early rather than never. No other column changes meaning.

The EF Core store's schema script adds the same columns with guarded statements. Run it with `EfCoreSchema.EnsureAsync`, or put `EfCoreSchema.Script` in a migration ([EF Core store](/guide/stores/entity-framework-core)). Sent rows without `sent_at` are counted from `due_at` there too.

## Limits

- Deleting is not free. Each batch is a statement that scans an index, and a very large first run competes with the relay. Start with a window you can afford, and let the first cycles run off peak.
- The new indexes cost writes on `sent_at`, the inbox creation time and the quarantine resolution time. The indexes the relay uses are not changed.
- Deleting sent outbox rows lets the same message ID be staged again. An application that relies on the unique ID to refuse a late duplicate stage should keep the rows longer than that window.
- One cycle is bounded by rows, not by time. A statement that is slow stays slow.
- Retention needs a store that implements `IRetentionStore`. The in-memory, PostgreSQL and EF Core stores do; the host fails at start with any other.
