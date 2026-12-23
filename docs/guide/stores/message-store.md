---
title: Store contract and in-memory store
description: The IMessageStore contract, its optional capabilities, the in-memory store and the conformance kit every store must pass.
type: concept
area: durability
verified: 5457b84
---

# Message store contract and in-memory store

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the in-memory store, PostgreSQL 17.6 in Docker, SQL Server on LocalDB through EF Core. Not verified: any third-party store. Decision records: [ADR P1](/adr/P1-public-api-shape-rules-for-1-0), [ADR M14](/adr/M14-retention-and-receiver-supervision).
:::

The message store holds what must commit atomically with your business data: outbox rows, inbox records, saga state and relay leases. Everything the framework writes goes through one explicit transaction, so a message, its inbox record and the saga state it changed commit together or not at all. Design background is in [message store schema](/design/message-store-schema).

This page describes the store contract in `Sinew.Messaging` and the in-memory store. The PostgreSQL implementation is on [PostgreSQL message store](/guide/stores/postgresql-message-store). The EF Core store is on [EF Core message store](/guide/stores/entity-framework-core). Other stores are [not built](/guide/stores/other-stores).

## The contract

| Member | Purpose |
|---|---|
| `IMessageStore.BeginTransactionAsync` | Starts an `IStoreTransaction`. Disposing it without `CommitAsync` rolls back every write made through it. |
| `IStoreTransaction.StageAsync` | Writes an outbox row. |
| `IStoreTransaction.CancelStagedAsync` | Removes a staged row that no relay has claimed. Returns `false` otherwise. |
| `IStoreTransaction.RecordInboxAsync` | Inserts `(tenant, consumer, message ID)` with the payload hash and returns `Recorded`, `Duplicate` or `IdConflict`. A concurrent duplicate waits for the first transaction to end. |
| `IStoreTransaction.LoadSagaAsync`, `InsertSagaAsync`, `UpdateSagaAsync` | Saga records with optimistic concurrency. Insert throws `SagaConflictException` when the key exists; update throws it when the stored version is not the expected one. |
| `IMessageStore.ClaimOutboxAsync`, `MarkSentAsync`, `ReleaseOutboxAsync` | The relay's calls. Claims carry a fencing token. The relay marks and releases with the overloads that take the claimed rows: a store matches each row by its sequence, which is unique, and the token, and touches nothing else. The overloads that take message IDs match every unsent row with an ID and token, which can include another tenant's row with the same ID or another shard's row with the same token; a store written before the row overloads existed keeps working through their default implementations, with that weakness. |
| `IMessageStore.PurgeSagasAsync` | Deletes completed saga records past their purge time. |
| `ILeaseStore` | `TryAcquireAsync`, `RenewAsync`, `ReleaseAsync` for per-shard relay leases. A new acquisition always gets a larger fencing token; a renewal keeps it. |

A store takes every time decision (due rows, claim expiry, lease expiry, purge) from the `TimeProvider` it was created with, so tests control it.

Saga records are keyed by tenant, saga type and correlation ID, and keep completed instances as tombstones. The saga design named a separate `ISagaStore`; in the built code its methods are part of `IStoreTransaction`, so saga writes join the same transaction as the outbox and inbox without an ambient unit of work.

## The SPI and how it may change

The types a store, a transport or a wire profile author implements or receives are the service provider interface (SPI). They live in `Sinew.Messaging`; there is no separate abstractions package. They are public and frozen like the rest of the API at 1.0, with one rule for growth ([ADR P1](/adr/P1-public-api-shape-rules-for-1-0)): **the SPI grows only by new optional interfaces and new `init` members. An existing interface never gains a member or changes a signature.**

| Area | Types |
|---|---|
| Store | `IMessageStore`, `IStoreTransaction`, `ILeaseStore`, and the records they exchange: `OutboxMessage`, `ClaimedOutboxMessage`, `OutboxClaim`, `InboxEntry`, `InboxOutcome`, `SagaKey`, `SagaRecord`, `SagaStatus`, `SagaConflictException`, `Lease` |
| Optional store capabilities (tested with `is`) | `IReceiptTransaction`, `IRecurringTransaction`, `IQuarantineTransaction`, `IOutboxQuarantineStore`, `IRetentionStore`, `IOutboxBacklogStore` and their records (`ReceiptKey`, `ReceiptClaim`, `RecurringRecord`, `QuarantineEntry`, `QuarantineRecord`, `QuarantineQuery`, `OutboxBacklog`) |
| Transport | `ITransport`, `ITransportSender` and `IReceiver`, `SenderDescriptor`, `IMessageSink`, `IReceivedMessage`, the envelope and settlement records, `TransportCapabilities`, and the optional `IFaultReportingReceiver` and `IBacklogReportingReceiver` |
| Wire and keys | `IWireProfile`, `IContractCodec<T>`, `IMessageKeyProvider` |

What the rule means for an implementer: a library release can add a capability by adding an interface that your store or transport may also implement. The library tests for it and behaves as before when it is missing, so an implementation compiled against 1.0 keeps working. Adding a property to a record gives it a default that means "as before". See [retention](/guide/messaging/retention) for an example of an optional store interface.

## In-memory store

`InMemoryMessageStore` implements the contract in process, for tests and local development. Nothing survives the process. Its transactions buffer writes and apply them at commit, a second transaction that records the same inbox key waits for the first, and saga versions are checked both when the write is made and at commit. It is thread-safe.

## Conformance kit

`StoreConformanceTests` in `Sinew.Testing.Conformance` is the abstract set of cases every store must pass. Derive a class, implement `CreateStoreAsync(FakeTimeProvider, ct)` and return an empty store that reads the given clock.

| Cases | What they check |
|---|---|
| CK-S01 | Committed rows are claimable with their content; an uncommitted transaction leaves no outbox row, inbox record or saga. |
| CK-S02 | Claims are per shard, in staging order, skip rows not yet due, never overlap between concurrent claimers, and a stale fence cannot mark adopted rows. |
| CK-S03, CK-S04 | An unmarked claim expires and the same message is claimed again; a newer fence adopts older claims at once. |
| CK-S05, CK-S06 | Concurrent duplicates record once, a rolled-back record does not count, and the same ID with another payload is an `IdConflict`. The inbox is scoped by tenant and consumer. |
| CK-S09 | Second insert conflicts; updates raise the version; of concurrent updates from one version exactly one commits. |
| CK-S10 | A completed saga is a tombstone with its state intact until purged. Saga keys are scoped by tenant and type. |
| CK-S11 | Cancelling before the claim removes the row; cancelling after, or for an unknown ID, removes nothing. A cancel is exact while its transaction is open, is undone by a rollback and is scoped by tenant. |
| CK-S18 | Lease acquire, contend, renew and take over, with fencing tokens that only grow. |
| CK-S19 | Rows of transactions that commit out of staging order are claimed in commit order; sequence never goes backwards between claims; a rolled-back stager does not block others. |
| CK-S20, CK-S21 | String message IDs round trip exactly and are case sensitive; an ID is unique within its tenant. |
| CK-S22, CK-S23 | An inbox entry may replace the stored payload hash of a reused ID; a rolled-back replacement keeps the old hash. |
| CK-S24, CK-S25 | Marking or releasing claimed rows touches those rows only, matched by sequence and fence: not another tenant's row with the same message ID, nor another shard's row whose owner holds the same fence. |

Five more abstract classes cover the optional capabilities, and a store runs the ones it implements: `ReceiptStoreConformanceTests`, `RecurringStoreConformanceTests`, `QuarantineStoreConformanceTests`, `OutboxQuarantineStoreConformanceTests` and `RetentionStoreConformanceTests`.

Not covered yet: offset checkpoints, tenant isolation as a store-wide property (CK-S13), CDC, transaction limits and bulk dedupe (CK-S17). The in-memory, PostgreSQL and EF Core stores pass the cases that apply to them on `net10.0` and `net11.0`.

## Limits and non-goals

The contract has no offset checkpoints, no CDC and no bulk dedupe. Time decisions come from the `TimeProvider` the store is built with.

## Related

- [Message stores](/guide/stores/)
- [Message store schema](/design/message-store-schema)
- [Retention](/guide/messaging/retention)
