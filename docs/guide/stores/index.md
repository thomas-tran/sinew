# Message stores

::: info Status
Built today: the store contract with an in-memory store ([message store contract](/guide/stores/message-store)) PostgreSQL ([PostgreSQL message store](/guide/stores/postgresql-message-store)) and EF Core over SQL Server or PostgreSQL ([EF Core message store](/guide/stores/entity-framework-core)). Registration is `services.AddSinewMessaging(m => m.UsePostgreSql(dataSource))` or `m.UseInMemoryStore()` ([publishing integration events](/guide/messaging/publishing-integration-events)); the `AddSinew(o => o.UsePostgreSql(connectionStringName: ...))` form shown below, configuration sections, migrations through the CLI and every other store on this page are planned and not available yet.
:::


The message store is the part of your service's own database that holds the outbox, the inbox or offset checkpoints, idempotency receipts, saga state, parked messages and quarantine. Keeping these next to your business data is what lets a message commit atomically with the order that caused it. You choose a store once per service, in configuration, and it should be the database the service already uses.

## Quick start

```csharp
builder.Services.AddSinew(o =>
{
    o.UsePostgreSql(connectionStringName: "Orders");
    // o.UseSqlServer(connectionStringName: "Payments");
    // o.UseEntityFrameworkCore<OrdersDb>();
    // o.UseCosmosDb(connectionStringName: "Shipping");
    // o.UseDynamoDb(...);
});
```

```json
{
  "Sinew": {
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" }
  }
}
```

Install the framework tables before the first deployment with `dotnet sinew store migrate`, or generate a script for your DBA with `dotnet sinew store script`. Each store page shows the details.

## Support matrix

| Database | Version 1 status | Transaction scope | Relay | Notes |
|---|---|---|---|---|
| [PostgreSQL](/guide/stores/postgresql) (incl. Aurora, AlloyDB, Cloud SQL, Azure) | Core | Database transaction | Signal, or CDC by logical decoding | Row-level security for shared tenancy; one replication slot per database |
| [SQL Server](/guide/stores/sql-server) (incl. Azure SQL, RDS, Cloud SQL) | Core | Database transaction | Signal, or CDC (5 s; 20 s on Azure SQL Database) | Row-level security for shared tenancy |
| [EF Core](/guide/stores/entity-framework-core) over either | Core (built) | The `DbContext` transaction | As above (signal only today) | Your `SaveChanges` writes the outbox row |
| [Cosmos DB](/guide/stores/cosmos-db) (NoSQL API) | GA scope (stage 5) | Transactional batch in one logical partition | Change feed | Hierarchical partition key with tenant first |
| [DynamoDB](/guide/stores/dynamodb) | GA scope (stage 5) | `TransactWriteItems` (100 items, 4 MB) | DynamoDB Streams | Tenant prefix in partition keys |
| [MongoDB, SQLite](/guide/stores/other-stores) | Deferred | Multi-document or database transaction | Change streams or polling | SQLite for edge gateways |
| [MySQL, Spanner](/guide/stores/other-stores) | Deferred | Database transaction; Spanner up to 80,000 mutations per commit | Binlog or polling; Spanner change streams | Added when a team needs them |
| [Aurora DSQL](/guide/stores/other-stores#aurora-dsql) | Not supported | — | — | No `SKIP LOCKED`; at most 3,000 modified rows per transaction |

"Core" ships in the messaging-core stage. "GA scope" ships before general availability, in the hyperscale stage. "Deferred" means the package name is reserved and the design is known, but it is built when a team needs it. The in-memory store (`InMemory`) is for tests only.

## How to choose

Start from the database the service already owns. The store must be the same database as your business data, or the outbox is not atomic with it.

| If your service... | Use | Because |
|---|---|---|
| Uses EF Core on PostgreSQL or SQL Server | `UseEntityFrameworkCore<TDbContext>()` | The unit of work saves your `DbContext` in the same transaction |
| Uses Dapper or ADO.NET on PostgreSQL | `UsePostgreSql(...)` | The unit of work exposes the open connection and transaction |
| Uses Dapper or ADO.NET on SQL Server | `UseSqlServer(...)` | Same |
| Uses Cosmos DB for its data (Cart, Shipping) | `UseCosmosDb(...)` | Outbox documents live in your container and partition |
| Uses DynamoDB for its data | `UseDynamoDb(...)` | Outbox items join your `TransactWriteItems` |
| Has no database (Storefront clickstream) | No store; best-effort routes only | Durable routes need a store; startup refuses them without one |
| Runs on an edge gateway | SQLite (deferred) with the durable-local transport | Store-and-forward with no server database |

Then check three things:

1. **Transaction scope fits your writes.** On Cosmos DB, everything a handler writes must be in one logical partition. On DynamoDB, a handler's business items plus the framework's items must fit in 100 items and 4 MB. If they do not, the handler must be idempotent and declare it; see [idempotency](/guide/durability/idempotency#layer-4-consumer).
2. **Relay latency fits your target at your tier.** At T3 and above you will want CDC. SQL Server CDC adds 5–20 s, so SQL Server services that need sub-second delivery at T3 keep partitioned signal relays.
3. **Tenancy model is supported.** Row-level security needs PostgreSQL or SQL Server. Cosmos DB and DynamoDB isolate tenants by partition key. See [multi-tenancy](/guide/multi-tenancy).

## Transaction scope per store

| Store | What commits together | Savepoints | What does not fit |
|---|---|---|---|
| PostgreSQL, SQL Server | Everything in the database, across any tables | Yes | Writes to another database or an external API |
| EF Core | The `DbContext`'s changes, `ExecuteUpdate`/`ExecuteDelete` calls and framework rows | Yes | A second `DbContext` on another database |
| Cosmos DB | Up to 100 operations and 2 MB in one logical partition of one container | No | Writes to another partition or container; cross-partition transactions are in preview and not relied on |
| DynamoDB | Up to 100 items and 4 MB across tables in one account and region | No | Larger transactions; writes in another region |
| MongoDB (deferred) | Multi-document transaction on a replica set | No | — |
| SQLite (deferred) | Database transaction | Yes | — |

The framework's own writes count toward the NoSQL limits: one idempotency receipt or one inbox record per transaction, plus one item or document per staged message. A saga adds its state.

## Relay options per store

| Store | Signal + sweeper | CDC | CDC latency when healthy |
|---|---|---|---|
| PostgreSQL | Yes (`FOR UPDATE SKIP LOCKED`) | Logical decoding, one replication slot per database | Typically sub-second |
| SQL Server | Yes (`UPDLOCK, READPAST, ROWLOCK`) | SQL Server CDC | 5 s capture polling; about 20 s on Azure SQL Database, no SLA |
| Cosmos DB | No | Change feed (always) | Near real-time; tune `PollDelay` (SDK default 5 s) |
| DynamoDB | No | DynamoDB Streams (always) | Near real-time; 24-hour stream retention |
| MongoDB (deferred) | Polling | Change streams | — |
| SQLite (deferred) | Polling | — | — |

Cosmos DB and DynamoDB always use their change stream, because they have no efficient `SKIP LOCKED` claim. For database-per-tenant on PostgreSQL with many tenants, signal mode is used, because each database needs its own replication slot. See [relay modes](/guide/durability/#relay-modes).

## Managed offerings per cloud

| Need | Azure | AWS | Google Cloud |
|---|---|---|---|
| PostgreSQL | Azure Database for PostgreSQL | RDS and Aurora PostgreSQL | Cloud SQL for PostgreSQL, AlloyDB |
| SQL Server | Azure SQL Database, Managed Instance | RDS for SQL Server | Cloud SQL for SQL Server |
| NoSQL | Cosmos DB | DynamoDB | Spanner (deferred) |
| CDC switch for the relay | Cosmos DB change feed; Azure SQL CDC (fixed 20 s); PostgreSQL `wal_level = logical` | `rds.logical_replication`; `rds_cdc_enable_db`; DynamoDB Streams | `cloudsql.logical_decoding`; `alloydb.logical_decoding`; `gcloudsql_cdc_enable_db` |
| Claim-check blobs | Blob Storage | S3 | Cloud Storage |

Aurora DSQL is not supported as a message store in version 1, and Google Datastream is not used as a relay because it cannot write to Pub/Sub or Kafka.

## What every store holds

| Table or document | Purpose | Written by |
|---|---|---|
| Outbox | Staged and scheduled messages, retries (`due_at`) | Unit of work; error actions |
| Inbox | (tenant, consumer, message ID, payload hash) | Consumer host |
| Offset checkpoints | Watermark and completed-offset set per partition | Consumer host |
| Idempotency receipts | (tenant, caller, route, key) with request hash and response | Unit of work |
| Saga state | State, version, processed-message set, tombstones | Saga runtime |
| Parked messages | Messages waiting behind a parked key on an ordered route | Consumer host |
| Quarantine | Entries with reason and fingerprint | Consumer host |
| Leases | Relay shards, recurring jobs, shard ownership, with fencing tokens | Relay, scheduler |

The full definitions per store are in [message store schema](/design/message-store-schema).

## Options common to all stores

| Key (`Sinew:Store:*`) | Default | Meaning |
|---|---|---|
| `Provider` | none | Store provider name |
| `ConnectionStringName` | none | Name in `ConnectionStrings` |
| `Schema` | `sinew` | Schema (SQL), table prefix (DynamoDB) or document type prefix (Cosmos DB) for framework objects |
| `Migrations` | `Validate` (`Apply` in Development) | `Validate`: refuse to start if the schema is older than the package; `Apply`: migrate at startup; `None` |

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Store unavailable | Durable commands fail before staging; consumers stop settling and the broker redelivers later |
| Schema older than the package | Startup fails with the required version and the `store migrate` command to run |
| Schema newer than the package (rollback) | Allowed within one major version; schema changes are additive and backward compatible |
| A handler's writes exceed the store's transaction scope | The store throws at commit; nothing commits. Fix the handler or declare it idempotent |

## Testing

`TestHost` uses the in-memory store, which enforces the same transaction rules as the real stores (it rolls back staged messages with the business change). For store-specific behaviour (row-level security, Cosmos DB partition scope, DynamoDB item limits), run integration tests against a container or emulator and use the store conformance kit in `Sinew.Testing`.

## Related

- [Durable messaging](/guide/durability/)
- [PostgreSQL](/guide/stores/postgresql)
- [SQL Server](/guide/stores/sql-server)
- [Multi-tenancy](/guide/multi-tenancy)
- [CDC relay](/guide/hyperscale/cdc-relay)
- [Message store schema](/design/message-store-schema)
