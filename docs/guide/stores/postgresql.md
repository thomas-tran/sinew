# PostgreSQL store

::: info Status
Built today: the PostgreSQL message store with outbox, inbox, saga state and relay leases, polling relay only. Read [PostgreSQL message store](/guide/stores/postgresql-message-store) for what exists. The rest of this page, including the `UsePostgreSql(connectionStringName: ...)` form shown here (the built form takes an `NpgsqlDataSource` on `AddSinewMessaging`), `IPostgreSqlUnitOfWork`, the CDC relay and row-level security, is the planned design and is not available yet.
:::


The PostgreSQL store keeps the outbox, inbox, receipts, saga state and quarantine in your service's PostgreSQL database and commits them in your database transaction. It is a core store: it supports both relay modes (signal + sweeper, and CDC through logical decoding), row-level security for shared tenancy, and every managed offering the architecture targets: Azure Database for PostgreSQL, Amazon RDS and Aurora PostgreSQL, Cloud SQL for PostgreSQL and AlloyDB.

In the e-commerce scenario, Orders (sharded by customer), Inventory (sharded by SKU) and Catalog use it.

## Quick start

Reference `Sinew.Store.PostgreSql` (or `Sinew.Store.EntityFrameworkCore` if you use EF Core; see [EF Core](/guide/stores/entity-framework-core)).

```csharp
builder.Services.AddSinew(o =>
{
    o.UsePostgreSql(connectionStringName: "Inventory", store =>
    {
        store.Schema = "sinew";            // default
        store.Migrations = StoreMigrations.Validate; // default outside Development
    });
    o.AddTransport("events", t => t.UseKafka("Kafka"));
    o.Route("inventory.*").To("events");
});
```

```json
{
  "ConnectionStrings": {
    "Inventory": "Host=inventory-db;Database=inventory;Username=inventory_app;Maximum Pool Size=100"
  },
  "Sinew": {
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Inventory" },
    "Relay": { "Mode": "Signal", "BatchSize": 100 }
  }
}
```

With Dapper or ADO.NET, inject `IPostgreSqlUnitOfWork` to use the connection and transaction the framework opened:

```csharp
public sealed class ReleaseStockHandler(IPostgreSqlUnitOfWork uow, IDispatcher dispatcher) : ICommandHandler<ReleaseStock>
{
    public async ValueTask HandleAsync(ReleaseStock cmd, CancellationToken ct)
    {
        await uow.Connection.ExecuteAsync(new CommandDefinition(
            """
            -- Record the release first: a reservation for this order that arrives later is refused
            INSERT INTO order_releases (order_id, released_at) VALUES (@OrderId, now())
            ON CONFLICT (order_id) DO NOTHING;

            -- Release only what the order still holds; a repeated ReleaseStock finds nothing
            UPDATE stock s SET available = s.available + r.quantity
            FROM stock_reservations r
            WHERE r.order_id = @OrderId AND r.sku = s.sku AND r.released_at IS NULL;
            UPDATE stock_reservations SET released_at = now()
            WHERE order_id = @OrderId AND released_at IS NULL;
            """,
            new { cmd.OrderId }, uow.Transaction, cancellationToken: ct));

        await dispatcher.PublishAsync(new StockReleased(cmd.OrderId), ct);
    }
}
```

The release record, the stock update, the reservation update, the `StockReleased` outbox row and the inbox row for `ReleaseStock` commit in one transaction. Compensating commands must be idempotent and order-tolerant: the saga may send `ReleaseStock` twice, and it can arrive before the `OrderPlaced` it compensates. `ReserveStock` checks `order_releases` first and publishes `StockReservationFailed` for a released order instead of reserving.

## Install and migrate the schema

The framework objects live in their own schema (`sinew` by default). Changes ship as idempotent, additive scripts, so a migration never requires downtime and a rolled-back application still works against a newer schema within the same major version.

```bash
# Apply all pending framework migrations (needs a role that can create objects in the schema)
dotnet sinew store migrate --provider PostgreSql --connection "$INVENTORY_DB_OWNER"

# Or produce a script for review and your own migration pipeline
dotnet sinew store script --provider PostgreSql --output sinew-postgresql.sql

# Script only the changes from a known version
dotnet sinew store script --provider PostgreSql --from 3 --output sinew-v3-to-latest.sql
```

At startup, with `Migrations = Validate`, the host reads `sinew.schema_version` and refuses to start if the schema is older than the package, printing the command to run. In Development the default is `Apply`. Never use `Apply` in production with an application role that can run DDL.

Separate the roles: migrations run as an owner, the application runs with DML rights only, and the CDC relay (if used) has its own role.

```sql
CREATE ROLE inventory_app LOGIN;
GRANT USAGE ON SCHEMA sinew TO inventory_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA sinew TO inventory_app;
ALTER DEFAULT PRIVILEGES FOR ROLE sinew_owner IN SCHEMA sinew
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO inventory_app;
```

## Key columns

The full DDL is in [message store schema](/design/message-store-schema). The columns you will meet when operating the store:

| Table | Key columns | Notes |
|---|---|---|
| `outbox` | `tenant_id`, `message_id` (uuid, UUIDv7), `shard`, `status`, `due_at`, `lease_owner`, `lease_until`, `fencing_token`, `created_at` | Partitioned by `created_at`; partial index on `(shard, due_at) WHERE status = 0` for claims |
| `scheduled_message` | `tenant_id`, `message_id`, `due_at` | Scheduled messages and retries; moved into `outbox` when due |
| `inbox` | `tenant_id`, `consumer`, `message_id`, `payload_hash`, `processed_at` | Primary key leads with `tenant_id`; partitioned by day |
| `offset_checkpoint` | `consumer`, `topic`, `partition`, `watermark`, `completed` | One row per partition |
| `idempotency_receipt` | `tenant_id`, `caller`, `route`, `client_key`, `request_hash`, `expires_at` | Partitioned by expiry |
| `saga_state`, `quarantine`, `parked_message`, `lease` | `tenant_id` leads every key | |

UUIDv7 message IDs are time-ordered, so inserts land at the right edge of the B-tree index instead of splitting pages across it. The built store keeps `message_id` as `text` (schema version 3), because a message ID is an opaque string of up to 128 characters; the default ID is still a UUIDv7, but its time ordering is no longer enforced by the column type. Databases at schema version 1 or 2, which were never released, are not upgraded: drop the schema and let it be created again.

## Claim query (signal mode)

In signal mode, one relay owns each outbox shard through a lease, and claims batches like this:

```sql
WITH next AS (
    SELECT tenant_id, message_id, created_at
    FROM sinew.outbox
    WHERE shard = @shard AND status = 0 AND due_at <= now()
    ORDER BY message_id
    LIMIT @batch_size
    FOR UPDATE SKIP LOCKED
)
UPDATE sinew.outbox o
SET status = 1, lease_owner = @owner, lease_until = now() + @lease, fencing_token = @fencing_token
FROM next
WHERE o.tenant_id = next.tenant_id AND o.message_id = next.message_id AND o.created_at = next.created_at
RETURNING o.tenant_id, o.message_id, o.message_type, o.destination, o.ordering_key, o.headers, o.payload;
```

After the broker acknowledges the batch, the relay marks it sent. The fencing token in the `WHERE` clause means a relay that lost its lease (a long GC pause, a network partition) cannot mark rows that a newer owner has claimed:

```sql
UPDATE sinew.outbox
SET status = 2, sent_at = now()
WHERE message_id = ANY(@message_ids) AND fencing_token = @fencing_token;
```

`ORDER BY message_id` keeps creation order within the shard, which is what preserves per-key order: a key always hashes to the same shard. `SKIP LOCKED` lets the sweeper and a newly started owner run alongside the old one without blocking on each other's locks.

## CDC with logical decoding

At T3 and above, switch the relay to CDC. The relay reads outbox inserts from the write-ahead log through a logical replication slot with the built-in `pgoutput` plugin. The hot database then does one insert per message and nothing else. Latency is typically sub-second.

### 1. Enable logical decoding on your offering

| Offering | Setting | Then |
|---|---|---|
| Self-managed PostgreSQL | `wal_level = logical`; size `max_replication_slots` and `max_wal_senders` | Restart |
| Azure Database for PostgreSQL (flexible server) | Server parameter `wal_level` = `logical` | Restart; `ALTER ROLE inventory_relay WITH REPLICATION;` |
| Amazon RDS for PostgreSQL, Aurora PostgreSQL | Parameter group (cluster group for Aurora): `rds.logical_replication = 1` | Reboot; `GRANT rds_replication TO inventory_relay;` |
| Cloud SQL for PostgreSQL | Database flag `cloudsql.logical_decoding = on` | Restart; `ALTER USER inventory_relay WITH REPLICATION;` |
| AlloyDB for PostgreSQL | Database flag `alloydb.logical_decoding = on` | Restart; `ALTER USER inventory_relay WITH REPLICATION;` |

### 2. Create the publication and grant the relay role

`store migrate` creates the publication when CDC is configured; the equivalent SQL is:

```sql
CREATE PUBLICATION sinew_outbox
    FOR TABLE sinew.outbox
    WITH (publish = 'insert', publish_via_partition_root = true);

GRANT USAGE ON SCHEMA sinew TO inventory_relay;
GRANT SELECT, INSERT, UPDATE ON sinew.outbox, sinew.lease TO inventory_relay;
```

`publish = 'insert'` keeps updates and partition drops out of the stream. `publish_via_partition_root` makes rows from every daily partition arrive as rows of `outbox`.

### 3. Configure the relay

```json
{
  "ConnectionStrings": {
    "InventoryRelay": "Host=inventory-db;Database=inventory;Username=inventory_relay"
  },
  "Sinew": {
    "Relay": {
      "Mode": "Cdc",
      "BatchSize": 500,
      "Cdc": {
        "ConnectionStringName": "InventoryRelay",
        "SlotName": "sinew_inventory",
        "PublicationName": "sinew_outbox",
        "PollDelay": "00:00:00.100"
      }
    }
  }
}
```

The relay creates the slot on first start if it is missing. Only the instance holding the relay lease streams from the slot, because a slot accepts one consumer. The relay confirms an LSN to PostgreSQL only after the broker has acknowledged every message up to it, so a crash re-sends from the last confirmed position and consumers drop the duplicates.

Replication connections cannot go through PgBouncer in transaction mode. Point `InventoryRelay` at the database directly.

### Watch the slot

An inactive or slow slot makes PostgreSQL keep WAL, and WAL fills the disk. This is the most important thing to monitor in CDC mode.

```sql
SELECT slot_name, active,
       pg_size_pretty(pg_wal_lsn_diff(pg_current_wal_lsn(), confirmed_flush_lsn)) AS retained_wal
FROM pg_replication_slots
WHERE slot_name LIKE 'sinew_%';
```

Set `max_slot_wal_keep_size` to cap how much WAL a slot can hold. If the cap is reached, PostgreSQL invalidates the slot. The relay detects this, creates a new slot, and runs a catch-up pass that re-sends every outbox row created since its last checkpoint. Consumers drop the duplicates. Nothing is lost as long as outbox partitions are not dropped before the catch-up, which is why partition cleanup waits for the relay checkpoint.

Logical slots and failover behave differently per offering and major version (PostgreSQL 17 adds failover slots). The relay's catch-up pass covers a slot lost in failover too; test it in your failover drill.

## Row-level security for tenancy

In the shared tenancy model, every framework table key leads with `tenant_id`, and the framework filters on it itself. Your business tables get row-level security so a bug in a query cannot read another seller's orders.

```sql
ALTER TABLE orders ENABLE ROW LEVEL SECURITY;
ALTER TABLE orders FORCE ROW LEVEL SECURITY;      -- applies to the table owner too

CREATE POLICY tenant_isolation ON orders
    USING      (tenant_id = current_setting('sinew.tenant_id', true))
    WITH CHECK (tenant_id = current_setting('sinew.tenant_id', true));
```

```csharp
o.Tenancy(t =>
{
    t.ResolveFrom(TenantSource.Claim("tid"));
    t.Catalog<SqlTenantCatalog>();
    t.Default(TenancyModel.Shared, Isolation.RowLevelSecurity);
});
```

With `Isolation.RowLevelSecurity`, the store runs `SELECT set_config('sinew.tenant_id', @tenant, true)` at the start of every transaction. The `true` makes it transaction-local, so the value never leaks to the next user of a pooled connection, including through PgBouncer in transaction mode. Query handlers are not transactional, so with this isolation the store wraps them in a short read-only transaction to get the same guarantee.

Rules that keep it safe:

- The application role must not be a superuser and must not have `BYPASSRLS`.
- `current_setting(..., true)` returns `NULL` when the setting is missing, so a code path without a tenant sees no rows. It fails closed.
- The CDC relay role reads only `sinew.outbox`. Do not grant it business tables.
- The store conformance kit runs cross-tenant leakage tests against your policies; see [multi-tenancy](/guide/multi-tenancy#testing-cross-tenant-leakage).

## Partitioning and cleanup

Large `DELETE` statements on hot tables cause bloat and lock contention. The store uses native range partitioning and drops whole partitions instead.

| Table | Partitioned by | Dropped when |
|---|---|---|
| `outbox` | `created_at`, daily | Older than 2 days **and** behind the relay checkpoint, **and** (signal mode) no unsent rows remain |
| `inbox` | `processed_at`, daily | Older than `Dedupe:RetentionDays` + 1 |
| `idempotency_receipt` | `expires_at`, daily | Expired |
| `quarantine` | `quarantined_at`, daily | Older than `Quarantine:RetentionDays` |

Scheduled messages and retries wait in `scheduled_message` and are inserted into `outbox` when due, so an outbox partition never holds a message due next month. A retention worker on the instance holding the `retention` lease creates partitions seven days ahead and detaches old ones with `DETACH PARTITION ... CONCURRENTLY` before dropping them.

In signal mode, the outbox is updated twice per message (claim and mark), which creates dead tuples. The store sets these on each new partition:

```sql
ALTER TABLE sinew.outbox_p20261205 SET (
    fillfactor = 80,                          -- room for HOT updates
    autovacuum_vacuum_scale_factor = 0.01,
    autovacuum_vacuum_cost_limit = 2000
);
```

## Performance tuning

| Lever | Guidance |
|---|---|
| `Relay:BatchSize` | 100 at T1–T2; 500 or more with CDC |
| `Relay:Shards` | Add shards when one relay cannot keep oldest outbox age flat. Each shard has one lease, so shards spread across instances |
| Connection pools | Budget `Maximum Pool Size` across instances, relay and consumers; the relay uses one connection per owned shard |
| PgBouncer | Transaction mode is supported for the application role (no session state is used). Not for replication connections |
| Batch handlers | Inbox rows are written with binary `COPY` into a temporary table, then one `INSERT ... ON CONFLICT DO NOTHING` |
| Hot SKUs | Keep stock in N bucket rows and reserve with conditional updates; see [scale tiers](/guide/hyperscale/scale-tiers) |
| `synchronous_commit` | Leave it on. Turning it off can lose committed outbox rows on a crash |
| Sharded databases | Orders is sharded by customer: each shard is its own store with its own relay and slot |

## Troubleshooting

| Symptom | Likely cause | Check | Fix |
|---|---|---|---|
| Startup fails: schema version older than package | Migrations not run | Error text shows both versions | `dotnet sinew store migrate` |
| Oldest outbox age growing (signal) | Broker down, relay lease stuck, slow claims | Relay logs; `lease` table; claim query plan | Restore broker; check the partial index is used; add shards |
| Retained WAL growing (CDC) | Relay stopped or slower than inserts | `pg_replication_slots` query above | Restart relay; scale batch size; check broker throughput |
| `permission denied to start WAL sender` / `must be superuser or replication role` | Relay role lacks replication | Role attributes | Apply the offering's grant from the CDC table |
| `logical decoding requires wal_level >= logical` | Setting not applied | `SHOW wal_level;` | Set the parameter and restart |
| Queries return no rows after enabling RLS | Tenant not resolved, or query runs outside the framework's connection | `SHOW sinew.tenant_id;` in the session | Resolve the tenant at the entry adapter; use the framework's connection |
| Rows from another tenant visible | Role has `BYPASSRLS`, or table missing `FORCE ROW LEVEL SECURITY` | `\du`, `\d+ orders` | Remove the attribute; force RLS |
| Lock waits on `outbox` | Long-running transactions holding claimed rows | `pg_stat_activity` for `idle in transaction` | Shorten handlers; set `idle_in_transaction_session_timeout` |

## Testing

Run integration tests against a real PostgreSQL in a container, and include the store conformance kit, which kills the relay between send and mark, expires leases, and checks tenant isolation.

```csharp
public sealed class InventoryStoreTests(PostgreSqlFixture db) : IClassFixture<PostgreSqlFixture>
{
    [Fact]
    public async Task Stock_and_outbox_commit_together()
    {
        await using var host = await TestHost.StartAsync(s =>
        {
            s.AddInventoryModule();
            s.ConfigureSinew(o => o.UsePostgreSql(connectionString: db.ConnectionString));
        });

        await host.ExecuteAndWaitAsync(() => host.DeliverAsync(new OrderPlaced(orderId, customerId, lines, 59.90m)));

        host.Published<StockReserved>().Should().ContainSingle();
    }
}
```

## Related

- [Message stores](/guide/stores/)
- [EF Core](/guide/stores/entity-framework-core)
- [CDC relay](/guide/hyperscale/cdc-relay)
- [Multi-tenancy](/guide/multi-tenancy)
- [Database-queue transport](/guide/transports/database-queues)
- [Message store schema](/design/message-store-schema)
