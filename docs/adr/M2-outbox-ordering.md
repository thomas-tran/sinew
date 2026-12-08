---
title: "M2: The outbox sequence is assigned at commit, not at insert"
description: Decision to assign the outbox sequence at commit so that relay order is commit order.
type: design
area: durability
verified: 0e051d9
---

# M2: The outbox sequence is assigned at commit, not at insert

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: PostgreSQL 17.6 in Docker and the in-memory store. Not verified: a standby, production scale.
:::

**Status:** Accepted by the product owner on 2026-12-06, implemented and merged · **Roadmap:** 0.6 · **Scope:** the store layer (PostgreSQL schema script, in-memory store, conformance kit)

## Context

The relay sends the rows of a shard in `sequence` order, and the documented ordering statement ([relay](/design/relay#ordering-guarantees)) is: for two messages with one ordering key, if M1's sequence is lower than M2's, M1 is delivered first. Partitioned sequential messaging (roadmap 2.2) builds on that statement.

The PostgreSQL store drew the sequence at insert (`GENERATED ALWAYS AS IDENTITY`). The relay only sees committed rows. Two transactions A and B can therefore draw 1 and 2 and commit in the order B, A:

1. The relay claims after B commits and sees only sequence 2.
2. A commits. The next claim returns sequence 1.

Sequence 2 was sent before sequence 1, so the statement above is false. If both rows are already committed at claim time, the claim sorts them by sequence and sends 1 then 2, although the commits happened in the other order. The observed order was sometimes sequence order and sometimes commit order, depending on when the relay polled.

Whether the application serializes the two transactions (an aggregate row lock) is outside the store's control. With such a lock the two transactions cannot interleave this way and the defect is invisible. Without it, the store gave no usable order. The schema design page already claims "per-key order in the outbox is the commit order of the producing transactions", which the implementation did not deliver.

The in-memory store assigns the sequence inside `CommitAsync` under its lock, so its sequence order was always commit order.

## Invariant

**Sequence order equals commit order for every row of one outbox.** A row becomes visible to the relay only after every row with a lower sequence is visible. A claim therefore never returns a row with a lower sequence than a row that an earlier claim returned, apart from rows that were not yet due, were released, or whose claim expired.

## Options considered

| # | Option | Sound? | Cost | Verdict |
|---|---|---|---|---|
| A | **Relay watermark: claim only rows below the lowest uncommitted sequence.** | Only if the relay can learn the lowest uncommitted sequence. | None on producers. | Not possible on PostgreSQL without extra machinery (below). Unnecessary for the in-memory store. |
| B | **Gate on `xmin`: stamp each row with `pg_current_xact_id()` and claim only rows whose transaction id is below `pg_snapshot_xmin(pg_current_snapshot())`.** | The gate is sound: a row below the horizon belongs to a finished transaction. The order is not. | None on producers. A write transaction open anywhere in the cluster, for any reason, holds the horizon back. | Rejected: the gate is sound but the order is not (below). |
| C | **Sequence gaps with a timeout:** treat a gap in the visible sequence as an in-flight transaction and wait up to N ms before skipping it. | No. A transaction slower than N ms inverts order, and a rolled-back sequence value looks the same as an in-flight one. | Latency up to N ms after every rollback. | Rejected: a guarantee that depends on a timeout is not a guarantee. |
| D | **Gapless counter row:** every stager increments one counter row and holds its lock until commit. | Yes. | Staging transactions serialize for their whole lifetime, including business work. They also hold the lock while waiting for business locks, which deadlocks with transactions that lock in the other order. | Rejected. |
| E | **Draw the sequence at commit, under a lock held until the transaction is visible.** A deferred constraint trigger takes a transaction-scoped advisory lock and draws the sequence from a sequence object. | Yes (argument below). | Staging transactions serialize on their commit window only (trigger to commit completion). One extra row update per row. | **Chosen.** |
| F | **Logical decoding (CDC).** The relay reads the write-ahead log, which is in commit order. | Yes. | More moving parts: replication slot, `wal_level=logical`, slot lag, one slot per database. | Already the design's CDC mode (relay design page). Not built, and not a fix for the signal-mode relay. |

### Why a relay-side watermark does not work on PostgreSQL (A, B)

A watermark needs the lowest sequence that some open transaction has drawn but not committed. PostgreSQL does not expose it: an uncommitted row is invisible to other sessions, and `nextval` is not transactional.

- Reading `last_value` of the sequence gives the highest value drawn, not which values belong to open transactions.
- Registering each drawn value as an advisory lock and reading `pg_locks` works only if drawing the number and taking the lock are atomic with respect to the relay. They are not: a stager can be descheduled between `nextval` and the lock request. Closing that window needs a mutex around every draw, which is option E with a smaller critical section and a more fragile implementation.
- Ordering by transaction id (option B) does not give sequence order. Transaction A takes id 100 when it first writes, transaction B takes id 101, B draws sequence 1 and A draws sequence 2. When A commits first, the ids below the horizon include A but not B, and the relay sends sequence 2 before sequence 1. Ordering by `(xid, sequence)` is stable, but it is not commit order either: a transaction that waits on a row lock held by another can have the lower id and the later commit, which is exactly the case where the application did serialize the two.

So a relay-side watermark is either unsound or equals a producer-side lock. Option E puts the lock where it is cheapest to hold.

### Why option E is sound

1. The trigger runs at commit, after the transaction's last statement. It takes `pg_advisory_xact_lock(1397509463, hashtext('<schema>.outbox'))` and then draws the sequence values for the transaction's rows, in insertion order.
2. PostgreSQL releases transaction-scoped advisory locks when the transaction ends, after it has become visible to other sessions (the commit clears the transaction from the shared process array before the locks are released).
3. The next stager can draw only after taking the lock, so it draws after the previous stager's rows are visible. A transaction that commits later has a higher sequence, and no transaction with a lower sequence can become visible after a higher one.
4. A rolled-back transaction never runs its deferred trigger, so it leaves no gap. A transaction that draws and then fails to commit leaves a gap, which is harmless: the relay does not need contiguity.
5. The sequence is created with the default `CACHE 1`, so values are handed out in the order of the calls. With a per-session cache, values drawn under the lock could still be non-monotonic across sessions.

This argument comes from reading the PostgreSQL documentation and behaviour, not from a formal model. The tests below exercise it under concurrency, but a concurrency test cannot prove the absence of a race.

## Decision

1. **PostgreSQL schema version 2.** `outbox.sequence` is nullable and unique, with no identity. `outbox_sequence` is a sequence object. `outbox_assign_sequence` is a PL/pgSQL function, called by a deferred `CONSTRAINT TRIGGER ... AFTER INSERT ... FOR EACH ROW` that is created if missing. Version 1 was a development layout that no release used; `EnsureAsync` refuses it with a message to drop the schema and does not upgrade it.
2. **One lock per outbox, not per shard.** Two transactions that stage on two shards in opposite order would take two shard locks in opposite order and deadlock at commit. A single lock cannot deadlock with itself. The price is that shards do not parallelize staging, only the relay.
3. **A row without a sequence fails the claim.** If the trigger is disabled (`ALTER TABLE ... DISABLE TRIGGER`, or `session_replication_role = replica`, which also disables it for logical replication apply and some restore tools), committed rows have a NULL sequence. The claim throws and names the trigger instead of skipping the row. The claim joins on `(tenant, message_id)`, not on `sequence`, for that reason: a join on a NULL sequence would match nothing and the row would never be sent, with no error.
4. **In-memory store: no code change.** It already draws the sequence in `CommitAsync` under its lock. The new conformance cases (CK-S19) pin that behaviour so a later change cannot lose it.
5. **SPI contract text.** `IMessageStore.ClaimOutboxAsync` and `ClaimedOutboxMessage.Sequence` now state that sequence order is commit order. No member or signature changed, so the other stores that implement the SPI (EF Core, SQL Server) must meet the invariant, and the CK-S19 cases decide whether they do.

## Consequences

### Producer throughput (measured)

Committed single-message staging transactions per second, one table, one shard, `postgres:17.6-alpine` in Docker Desktop on Windows 11, .NET 10, 2026-12-06, 300 transactions per worker, from `PostgreSqlStagingCostTests` (run with `--explicit only`). Two or three runs each; the ranges show the noise, which on a developer machine is large.

| Concurrent stagers | Before (sequence at insert) | After (sequence at commit) |
|---|---|---|
| 1 | 368 to 619 | 537 to 592 |
| 4 | 1,599 to 2,001 | 2,005 to 2,182 |
| 16 | 5,422 to 6,067 | 2,858 to 2,902 |

Reading: with one or four writers the difference is within noise. With sixteen, throughput roughly halves, because commits that used to overlap (group commit) now queue behind one lock for the length of a commit. After the change the ceiling is roughly one over the commit latency of the machine, about 2,900 per second here, on a container with a virtualized disk. Faster flush hardware raises it; `synchronous_commit = off` raises it further at the cost of losing the most recent commits on a crash. This is a single machine and not a benchmark, and it says nothing about a production server.

Transactions that stage nothing take no lock and are unaffected. Each staged row also costs one extra row version (the trigger updates the row), so write-ahead log volume per message grows; this was not measured.

### Relay latency

Unchanged. The relay never waits: it claims what is visible, and visible rows are already in order. There is no hold-back interval and no timeout.

### Limits

- **Single primary.** Visibility order is the order on the primary. A relay that reads a hot standby sees replay order, which is commit order, so the invariant should hold there too, but this was not tested.
- **Deferred constraint checks.** A deferred foreign-key or other constraint check that fires after the outbox trigger runs while the lock is held. If it waits for a row lock held by a transaction that is itself waiting for this lock, the pair deadlocks at commit, PostgreSQL aborts one of them after `deadlock_timeout`, and the application sees a commit failure to retry. Ordinary (non-deferred) constraints are checked before commit and are not affected.
- **Prepared transactions.** `PREPARE TRANSACTION` fires the trigger and keeps the lock until `COMMIT PREPARED`, which blocks every other stager. Do not stage messages in prepared transactions.
- **Slow commit.** A stager that is slow to commit (slow flush, a distant synchronous standby) holds up every other stager for that time. With `synchronous_commit` and a remote synchronous standby the lock lasts a round trip.
- **Tools that bypass triggers** (decision 3) produce rows that fail the claim until repaired.
- **Several schemas.** The lock key includes the schema name, so two Sinew schemas in one database do not serialize each other. Two applications sharing one schema share the lock, as they already share relay leases.
- **SQL Server.** The schema page says identity values there are monotonic across sessions, which is about allocation, not visibility; an identity value drawn at insert has the same inversion. The SQL Server and EF Core stores need the same decision, and this ADR does not make it for them.

## What was verified

- Four tests failed on the old store before the change and pass after: the two CK-S19 cases that exercise order, and two PostgreSQL concurrency tests (two concurrent transactions, and eight stagers against a claiming relay).
- A rolled-back stager does not block later rows (CK-S19, both stores).
- Opposite-shard staging does not deadlock (six workers, 25 transactions each).
- A disabled trigger fails the claim with a message, and a version 1 database is refused.
- The in-memory store passes the new kit cases without change.

Not verified: behaviour on a standby, behaviour with a remote synchronous standby, write-ahead log volume, production-scale throughput, and PostgreSQL versions other than 17.6 (`CREATE CONSTRAINT TRIGGER` and transaction-scoped advisory locks are old features, but only 17.6 was run).
