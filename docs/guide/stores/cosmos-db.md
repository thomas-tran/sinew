---
title: Cosmos DB store
description: Keep the outbox, inbox and saga state in Azure Cosmos DB for NoSQL, commit them with your own documents, and know the limits first.
type: guide
area: durability
verified: develop e9aa58c
---

# Cosmos DB store

::: info Status
Built. New after 1.0.0, not on NuGet yet. Tested on .NET 10 and .NET 11. Verified against: the Azure Cosmos DB emulator for Linux (`vnext-EN20261123`) in Docker, in gateway mode. Not verified: a real Azure account, Entra ID sign-in and its roles, direct mode, session consistency between replicas, request-unit cost, real throttling, throughput. Decision record: [ADR M21](/adr/M21-cosmos-db-store).
:::

`Sinew.Store.CosmosDb` keeps the messages of a service in a Cosmos DB container: outbox, inbox, sagas, quarantine, idempotency receipts, recurring schedules and relay leases. A message commits with your own documents, or not at all.

Read this table first. If one row does not fit, use [PostgreSQL](/guide/stores/postgresql) or the [EF Core store](/guide/stores/entity-framework-core).

| Limit | Why |
|---|---|
| Your documents commit with a message only if they are in the same container and have the same partition key value as the store | A Cosmos DB transaction covers one logical partition |
| 100 operations and 2 MB for each transaction, so at most 99 messages | Limits of a transactional batch |
| All data of the store shares 20 GB and 10,000 request units per second | Limits of one logical partition |
| Transactions that stage messages commit one at a time, across all instances | Messages are numbered in commit order |
| One write region | With several, two regions could handle one message |

## Prerequisites

- `Sinew.Messaging`, `Sinew.Store.CosmosDb` and a transport.
- An Azure Cosmos DB for NoSQL account with one write region, and session consistency or stronger.
- An identity for the service with the data plane role Cosmos DB Built-in Data Contributor on the container.
- Another identity, for the deployment, that may create the container.

## Steps

### 1. Create the container

Create it from a deployment step. The store never creates or changes it.

<<< @/../tests/Sinew.Store.CosmosDb.Tests/DocSamples/CosmosDbSamples.cs#create-container{csharp}

If you use Bicep or Terraform, give the container these settings:

| Setting | Value |
|---|---|
| Partition key path | `/pk`, or the one you set in `PartitionKeyPath` |
| Default time to live | `-1`: on, with no default |
| Indexing mode | Consistent |
| Paths left out of the index | `/envelope/?`, `/payload/?`, `/payloadHash/?`, `/requestHash/?`, `/result/?`, `/state/?`, `/recentMessageIds/*`, `/lastError/?`, `/description/?`, `/resolutionNote/?`. Optional; it makes writes cheaper |

### 2. Register the store

<<< @/../tests/Sinew.Store.CosmosDb.Tests/DocSamples/CosmosDbSamples.cs#register-cosmos-db{csharp}

Leave the credential out to use `DefaultAzureCredential`. The endpoint may hold nothing but the host: a key or a connection string is refused, and the error does not repeat it. Another overload takes a function that returns your own `CosmosClient`. Use it to share the client of your repositories, or for the emulator.

The host does not start when the container is missing, has other settings than the table above, or belongs to an account with weaker consistency or several write regions.

### 3. Commit your own documents with a message

<<< @/../tests/Sinew.Store.CosmosDb.Tests/DocSamples/CosmosDbSamples.cs#enlist{csharp}

- Add one operation in each `Enlist` call. The callback runs again when a commit is repeated, so it must only add the operation.
- In a handler, cast `StoreTransactionAccessor.Current` to `CosmosDbStoreTransaction`.
- Read your documents through `Container` and `PartitionKey` of the transaction. A read does not see what the transaction has not committed.

## Expected result

The order and its message are both in the container, or neither is. The relay sends the message, and the consumer's own writes commit with its inbox record.

## Configuration

| `CosmosDbStoreOptions` | Default | Range | Effect |
|---|---|---|---|
| `Partition` | `sinew` | Not empty | The partition key value of every document of the store. Give each service its own |
| `PartitionKeyPath` | `/pk` | One top-level property that the store does not use itself | The partition key path of the container |
| `LockDuration` | 1 minute | More than 0, at most 1 day | How long a crashed instance can keep others from the same message |

## How the guarantees map to Cosmos DB

- **Order.** Every commit that stages messages also replaces one sequence document by its ETag, in the same batch. So the order of the numbers is the order of the commits. An instance that loses the race numbers its messages again and repeats the batch, and `sinew.cosmosdb.sequence.conflicts` counts it.
- **Inbox, receipts and schedules.** A batch cannot make a second transaction wait. The store takes a lock document first, and the commit deletes it by its ETag. A transaction whose lock was taken over cannot commit.
- **Sagas.** A version and the ETag. The second writer gets a `SagaConflictException`.
- **Lost answers.** When Cosmos DB does not say whether a commit was applied, the store sends the same batch again, up to four times. It is applied once.

## Behaviour under failure

| Failure | What the framework does | What you see | What you do |
|---|---|---|---|
| Too many requests (429) | The SDK waits and retries. After that the commit fails and nothing is written | `CosmosException` with status 429 | Raise the throughput |
| No answer after four attempts | The commit fails and the outcome is unknown | `InvalidOperationException` that says so | Repeat the work with the same message ID or idempotency key |
| The transaction is over a batch limit | Nothing is written | `InvalidOperationException` with the count or the size | Split the work |
| An enlisted write is refused | Nothing is written | `CosmosException` with its number and status | Fix the write |
| An instance crashes in a transaction | Its writes are gone. The same message waits until the lock expires | A delay of up to `LockDuration` | Nothing |
| A rollback cannot release its locks | They expire | Log event 560 | Check the connection to the account |
| The account cannot be reached | A transaction fails when it begins | The health check reports it | Restore the account |

## Security considerations

- The store signs in with Entra ID. Turn off key access on the account (`disableLocalAuth`).
- A payload of a contract that is not [encrypted](/guide/security/encryption) can be read by everyone who can read the container.
- Document IDs are hashes, so tenants, message IDs and idempotency keys are not in them. They are in the documents.
- Errors and logs of the store name no tenant, message or key. The refusal of a duplicate message ID is the exception: it names the ID.

## Limits

- Payloads are stored as Base64, which adds a third, so a payload of about 1.5 MB does not fit. A [claim check](/guide/durability/claim-check) does not help: it stores the payload when the relay sends, not when you stage.
- Each inbox record or receipt costs two operations of the batch.
- `PurgeReceiptsAsync` deletes at once, not at the commit.
- Only lock and commit documents expire by themselves. Turn on [retention](/guide/messaging/retention) for the rest, or the partition fills up.
- The change feed is not used: the relay polls.

## Related

- [Message stores](/guide/stores/)
- [Azure](/guide/cloud/azure)
- [Outbox and relay](/guide/messaging/outbox-and-relay)
- [Metrics](/reference/metrics)
