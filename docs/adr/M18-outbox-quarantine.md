---
title: "M18: Outbox quarantine"
description: Decision on parking a damaged outbox row instead of blocking its shard, where the row is kept, which rows qualify and how an operator puts one back.
type: design
area: messaging
verified: d6af5f1
---

# M18: Outbox quarantine

::: info Status
Built, off by default. Tested on .NET 10 and .NET 11. Verified against: the in-memory store, PostgreSQL 17.6 (container `postgres:17.6-alpine`) with the ADO.NET and EF Core stores, and SQL Server 2025 on LocalDB (engine 17.0.4025.3) with the EF Core store, through the conformance kit `OutboxQuarantineStoreConformanceTests`, the relay and service tests and the runbook repair statements. Not verified: a process or database killed during a move, the SQL Server container image, Native AOT of the new code, a rolling upgrade with 1.0.0 hosts. Not built: a repair command.
:::

**Status:** Proposed by the implementer on 2026-12-23, not yet reviewed by the product owner · **Roadmap:** After 1.0, section 2 (from item 3 of `docs/engineering/v1-decisions.md`) · **Scope:** `Sinew.Messaging` (`RelayOptions.UnreadableRows`, `IOutboxQuarantineStore`, `QuarantineService`), the PostgreSQL and EF Core stores, `Sinew.Testing.Conformance`, `Sinew.AspNetCore`, `Sinew.Tool` · **Builds on:** [M10](/adr/M10-consumer-lifecycle-and-failure-policies), [M14](/adr/M14-retention-and-receiver-supervision), [M16](/adr/M16-quarantine-operator-endpoints-and-cli)

## Context

An outbox row whose stored envelope cannot be read blocks its shard: the relay does not know whether a later row of the same key may overtake it. Since 1.0 only that shard waits, but it waits until a person removes the row with SQL. For 1.0 the owner accepted that, with an opt-in quarantine to follow. A service whose messages do not depend on each other would rather lose the order around one bad row than stop a shard.

## Invariants

1. **Off by default, and off means as in 1.0.0.**
2. **A row is in the outbox or in the quarantine, never in both and never in neither.** Each move is one transaction.
3. **Only a row that no build can read is parked.** When the cause is not certain, the shard blocks.
4. **A released row keeps its message ID**, so a consumer's inbox still recognises it.
5. **No schema change, additive public API only.**
6. **No payload, header value or business ID in logs, exceptions or metric tags.**

## Decisions

### 1. The row goes to the existing quarantine table

| Option | For | Against |
|---|---|---|
| **A. The `quarantine` table, with a reserved consumer name (chosen)** | No schema change, so a 1.0.0 database needs no upgrade. Listing, reading, discarding, retention, the endpoints and the tool work as they are | The table has no columns for destination, key, shard and due time, so the row is wrapped in the `envelope` column |
| B. A third `status` value in `outbox` | The row never moves | No columns for who resolved it, when and why; a second set of operator calls; every query on `status` in three stores has to be checked again |
| C. A new table | Typed columns | A schema change in three stores and a migration for EF Core adopters, plus the second set of operator calls |

The record has the consumer name `sinew.outbox-relay` and the reason `UnreadableOutboxRow`. Its `envelope` is a versioned JSON object with every outbox column that matters and the damaged envelope in Base64. Its `payload` is the payload, unchanged. The wrapper is plain JSON and not a binary form, so an operator can repair it with the SQL functions of the database; the reader accepts what those functions write.

The unique index allows one active record per tenant, consumer and message ID. A second damaged row with the same ID can exist only when the first was parked and the message was staged again. It is recorded without a message ID, which the table allows; the wrapper still has it. Refusing the move would block the shard, and dropping the row would lose it.

### 2. What counts as damaged

A row is parked only when `EnvelopeFormat` refuses its bytes **and** the bytes do not claim something this build does not know. These block the shard under either policy:

- a format version, CloudEvents version, encryption algorithm or encryption scheme this build does not know, because a newer build wrote the row and an upgraded relay will send it;
- a wire profile that throws, because the row is fine and the configuration may not be;
- a row without a sequence, which the store refuses at the claim;
- a store or transport failure, a timeout or a cancellation, which says nothing about the row.

The relay asks the question only after preparing the claim failed, so a healthy cycle does no extra work.

### 3. An option with two named values

`RelayOptions.UnreadableRows` is `Block` or `Quarantine`. A `bool` was rejected because the default would read as "off" when it is a policy with a guarantee of its own, and a third policy could not be added.

**`Quarantine` breaks per-key order for the ordering key of the parked row.** The relay could instead hold every later row of that key. That needs a "parked key" state in each store and in the claim query, and an unordered row would gain nothing from it. It can be added as a third value.

### 4. An optional store interface

`IOutboxQuarantineStore` has two calls, one per direction, and the relay tests for it with `is`, as retention does with `IRetentionStore`. The relay throws when it is created with `Quarantine` and a store that lacks the interface, so the host does not start. The interface does not extend `IQuarantineTransaction` with a delete of an outbox row, because a third-party store would then have to get the fence check and the transaction right in two places.

The move matches the row by sequence, fence and unsent status, as marking a row sent does. A relay that lost its lease therefore moves nothing. After the moves the relay renews its lease before it sends.

### 5. A release is a replay

`QuarantineService.ReplayAsync` puts a parked outbox row back in the outbox instead of running a handler, and returns `Released` or `AlreadyInOutbox`. A separate method, endpoint and command would leave an operator to find out which one a record needs.

A release refuses a row that is still damaged, so in practice it follows a repair or an upgrade that reads more. It also refuses an envelope that names another message or tenant than the row. The row keeps its shard, because rows of its key may wait there; if the shard count is now lower, the shard is computed again, because no relay would claim the old one. It gets a new sequence, so it is sent last.

`ReplayOutcome` gains two values. A caller that switches over it and throws on an unknown value needs two more cases.

### 6. Signals

Event 106 (error) and `sinew.relay.rows.quarantined` for a parked row, event 107 (error) when the store refused the move, event 215 for a release. They carry the shard and the quarantine ID. The parked row also counts in `sinew.quarantine.added`, so an existing alert on quarantine growth sees it. A shard whose damaged row was parked is healthy.

## Consequences

- One damaged row no longer stops a shard, for a service that chose so.
- An operator has to watch a second place: a parked message was committed and not sent.
- During a rolling upgrade, a 1.0.0 host lists the records but answers `UnknownConsumer` to a replay and leaves them active. A 1.0.0 `sinew` tool prints an unknown outcome and exits 2, although the service released the row.
- `CancelStaged` does not find a scheduled message that was parked. Discard the record instead.

## Risks

| Risk | Mitigation | Residual |
|---|---|---|
| A fault in the reader makes good rows look damaged, and a relay parks many | Unknown formats are not damage; the counter and event 106; every byte is kept | A row that a fixed build can read is released without a repair, but after later messages of its key |
| An adopter turns it on for an ordered route | The option's documentation, the ordering pages and the runbook say what is lost | The adopter's choice |
| A message with the same ID is staged between the check and the insert of a release | The unique key of the outbox refuses it and the transaction rolls back | The operator sees a database error instead of `AlreadyInOutbox` |

## Revisit when

An adopter needs order and progress at once (a parked-key state), or repairs rows often enough to want a command for it.
