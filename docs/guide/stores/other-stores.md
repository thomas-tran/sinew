# Other stores

This page covers stores outside the version 1 core: MongoDB and SQLite (deferred, design known), MySQL and Spanner (deferred until a team needs them), Aurora DSQL (not supported), the in-memory store for tests, and how to write your own store. If you are choosing a store for a new service today, start with the [support matrix](/guide/stores/).

"Deferred" means the package name is reserved, the store interfaces are designed to accommodate it, and the behaviour below is the plan. It is not built or tested yet. Do not plan a production launch on a deferred store without talking to the platform team.

## MongoDB

| Aspect | Design |
|---|---|
| Status | Deferred |
| Package | `Sinew.Store.MongoDb` |
| Transaction scope | Multi-document transaction (needs a replica set or sharded cluster, not a standalone server) |
| Relay | Change streams on the outbox collection, or polling |
| Savepoints | None |

```csharp
builder.Services.AddSinew(o =>
{
    o.UseMongoDb(connectionStringName: "Reviews", mongo => mongo.Database = "reviews");
});
```

The unit of work opens a client session and a transaction; handlers write through `IMongoDbUnitOfWork.Session` so their writes join it. Framework documents live in their own collections (`sinew.outbox`, `sinew.inbox`, ...) in the same database, and a transaction can span collections.

Things to know before you rely on it:

- **Transactions have a lifetime limit** (`transactionLifetimeLimitSeconds`, 60 seconds by default on the server). Long handlers abort; keep them short or split them.
- **Documents are limited to 16 MB.** Large payloads go through [claim check](/guide/durability/claim-check).
- **Change streams need a resume token.** The relay stores it as its checkpoint. If the oplog rolls past the token during an outage, the relay falls back to scanning the outbox collection for documents created after its last checkpoint, as the DynamoDB relay does after its 24-hour stream window.
- **Write concern** must be `majority` for the outbox, or a failover can lose a committed message.
- **Tenancy:** the tenant leads every framework index; for MongoDB Atlas, database-per-tenant is the dedicated option.

## SQLite (edge gateways)

| Aspect | Design |
|---|---|
| Status | Deferred |
| Package | `Sinew.Store.Sqlite` |
| Transaction scope | Database transaction |
| Relay | Polling (no change log) |
| Savepoints | Yes |

SQLite is for edge gateways: an ARM64 box in a warehouse or store that must keep working when its uplink drops. Pair it with the durable-local transport for store-and-forward. The gateway commits device readings and outgoing messages locally, and the relay forwards them to the cloud broker when the connection returns.

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSinew(o =>
{
    o.UseSqlite(connectionStringName: "Gateway");   // "Data Source=/var/lib/gateway/messages.db"
    o.AddTransport("cloud", t => t.UseMqtt("Uplink"));
    o.Route("telemetry.*").To("cloud");
});
```

Things to know:

- **One writer at a time.** SQLite serializes writes. The store enables WAL mode so readers do not block the writer, but throughput is bounded by a single disk. That is fine for a gateway, not for a service.
- **Polling relay.** The relay polls the outbox at a short interval (default 1 s) and is also signalled in-process after each commit, so latency is low while the uplink is up.
- **Disk is the buffer.** During a long outage the outbox grows. Set a size budget and an alert, and decide per route what to shed first: best-effort telemetry routes skip the outbox entirely.
- **Native AOT.** The SQLite store is designed for AOT-published ARM64 gateway builds.

## MySQL

| Aspect | Design |
|---|---|
| Status | Deferred; added when a team needs it |
| Transaction scope | Database transaction (InnoDB) |
| Relay | Signal with `FOR UPDATE SKIP LOCKED` (MySQL 8.0 and later), or CDC from the binlog |
| Managed offerings | Azure Database for MySQL, Amazon RDS and Aurora MySQL, Cloud SQL for MySQL |

The design mirrors the PostgreSQL store. Binlog CDC would most likely be integrated (for example through Debezium) rather than built, in line with the build-or-integrate decision in the architecture. Row-level security does not exist in MySQL, so shared tenancy would rely on the framework's tenant filters and on views, which is weaker; schema-per-tenant or database-per-tenant would be preferred.

## Spanner

| Aspect | Design |
|---|---|
| Status | Deferred; added when a team needs it |
| Transaction scope | Read-write transaction, up to 80,000 mutations per commit |
| Relay | Spanner change streams, or polling |
| Notes | Google Cloud's NoSQL-scale relational option in the [support matrix](/guide/stores/) |

Spanner's transaction limit is generous, so the outbox fits comfortably inside business transactions. Primary keys must avoid monotonically increasing values to prevent hotspots: a UUIDv7 message ID is time-ordered, so the outbox key would lead with a hash of the shard or ordering key rather than the message ID.

## Aurora DSQL

Aurora DSQL is **not supported** as a message store in version 1. Two of its documented properties conflict with what the store needs:

- **No `SKIP LOCKED`.** Signal-mode relays claim outbox rows with `FOR UPDATE SKIP LOCKED` so that a sweeper and a relay never block each other. Without it, claims would contend or need a different protocol.
- **At most 3,000 modified rows per transaction.** A batch handler that writes 1,000 stock rows plus outbox and inbox rows can approach that budget, and partition-based cleanup assumes large set operations.

For a new service that needs durable messaging on AWS, use Aurora PostgreSQL or RDS for PostgreSQL. If a service must stay on Aurora DSQL, its outbox has to live in another database, so business writes and messages are not atomic: make the handlers idempotent and declare it, or keep that service's integration events best-effort.

Google Datastream is similarly not used as a relay, because it cannot write to Pub/Sub or Kafka.

## In-memory store (tests)

`UseInMemory` (provider `InMemory`) is the store `TestHost` uses. It implements the full store SPI, rolls back staged messages with the business change, enforces dedupe and records quarantine, but keeps nothing across restarts. Never use it in a deployed service; startup refuses it outside the `Development` and `Testing` environments.

## Writing your own store

A store is a set of interfaces from the store SPI:

| Interface | Responsibility |
|---|---|
| `IMessageStore` | Append outbox rows; claim with lease and fence, or expose a change feed; schedule retries |
| `IDedupeStore` | Inbox insert-if-absent, or offset checkpoint per partition; bulk variants |
| `IIdempotencyStore` | Receipts per (tenant, caller, route, client key) with request hash |
| `ISagaStore` | Saga state with optimistic concurrency, in the same transaction as outgoing messages |
| `IQuarantineStore` | Quarantine entries with reason; operator redrive |
| `IUnitOfWork` | Join the business transaction; savepoints where supported |
| `ILeaseStore` | `TryAcquireAsync(resource, owner, ttl)` returning a `Lease` with a `FencingToken`; `RenewAsync`, `ReleaseAsync` |
| `ITenantCatalog` | Optional, if the store also hosts the tenant catalog |

**A store is supported when it passes the store conformance kit** in `Sinew.Testing`: happy path, batch commit, relay killed after send, consumer killed after commit, expired leases, concurrent duplicate API commands, transaction-limit behaviour and cross-tenant leakage. The [message store schema](/design/message-store-schema) and [relay design](/design/relay) pages describe the invariants the kit checks.

## Related

- [Message stores](/guide/stores/)
- [PostgreSQL](/guide/stores/postgresql)
- [Database-queue transport](/guide/transports/database-queues)
- [In-memory and durable-local transports](/guide/transports/in-memory)
- [Hosting](/guide/hosting)
- [Testing](/guide/testing)
