---
title: "M21: Azure Cosmos DB store"
description: Decision on one logical partition, a sequence document, lock documents and a witness for lost answers in the Cosmos DB message store.
type: design
area: durability
verified: develop e9aa58c
---

# M21: Azure Cosmos DB store

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the Azure Cosmos DB emulator for Linux. Not verified: a real account, Entra ID sign-in, consistency between replicas, request-unit cost, throughput.
:::

**Status:** Proposed by the implementer on 2026-12-25 and implemented; not reviewed by the product owner · **Roadmap:** section 3, new adapters and stores · **Scope:** `src/Stores/Sinew.Store.CosmosDb`, `MaxRowsPerTransaction` in the store conformance kits

## Context

The [store contract](/guide/stores/message-store) asks for an atomic commit of messages with business data, numbers in commit order, transactions that wait for each other on one key, and fencing. Cosmos DB offers one transaction: a transactional batch of at most 100 operations and 2 MB in one logical partition, sent at once. It has no locks and no interactive transaction.

## Decisions

### 1. One logical partition for the whole store

| Option | For | Against |
|---|---|---|
| **A. One partition key value for all documents (chosen)** | One batch can hold messages, inbox, saga, receipt and the documents of the application | 20 GB and 10,000 request units per second for each service |
| B. A partition for each outbox shard or aggregate | More throughput | An inbox record, a saga and the outgoing messages are in different partitions, so a handler cannot commit them together |

Option B gives up the guarantee the store exists for. The limits of A are on the first screen of the guide, and a service that needs more should use PostgreSQL.

### 2. The number comes from one document that every commit replaces

The relay must never pass a message that commits later with a lower number. A counter that is read before the commit does not give that, and neither does the time stamp of the service, which has seconds as its unit. The batch replaces the sequence document by its ETag, so two commits cannot use one number and the numbers follow the commits. Commits of one process queue in memory; processes compete and repeat.

The cost is one commit at a time, as with the advisory lock of the [PostgreSQL store](/adr/M2-outbox-ordering).

### 3. Locks are documents, deleted by the commit

A second delivery of one message must wait for the first, not run its handler beside it. The store creates a lock document before the handler runs. The commit deletes it by its ETag, in the batch, so a transaction whose lock expired and was taken over fails as a whole. A crash delays that message by `LockDuration` at most.

### 4. A commit without an answer is sent again

The batch has an operation that can succeed only once, so a second send is safe. When it conflicts, the store reads one document of the batch, the witness, which has the ID of the transaction. If the ID is there, the first send was applied.

### 5. Start is refused on settings that break a guarantee

Weak consistency, several write regions, another partition key path, a default time to live and lazy indexing would lose or repeat messages without an error. The store reads these settings at start and stops. It changes nothing: creating a container needs a right the service should not have.

### 6. The first-party SDK, with its Newtonsoft.Json reference

`Microsoft.Azure.Cosmos` is MIT licensed. Its build fails unless the project references `Newtonsoft.Json`, so the package does, at a version without known vulnerabilities. The documents of the store are written with `System.Text.Json` as streams, so the serializer you configure on the client does not touch them.

### 7. The conformance kits take the limit of a transaction

Two cases staged 120 messages in one transaction. They now stage them in several when a store declares `MaxRowsPerTransaction`. The default is unlimited, so nothing changes for other stores, and no assertion changed.

## Consequences

- New package `Sinew.Store.CosmosDb` and new public API in it. Two protected members in `Sinew.Testing.Conformance`.
- An outbox message is limited to about 1.5 MB, even with a [claim check](/adr/M19-claim-check), because the payload is stored at send.
- Not claimed: Native AOT.

## Related

- [Cosmos DB store](/guide/stores/cosmos-db)
- [M2: Outbox ordering](/adr/M2-outbox-ordering)
- [Message store schema](/design/message-store-schema)
