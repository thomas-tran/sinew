# SQL Server store

The SQL Server store keeps the outbox, inbox, receipts, saga state and quarantine in your service's SQL Server database and commits them in your transaction. It is a core store with both relay modes (signal + sweeper, and SQL Server CDC), row-level security for shared tenancy, and support for SQL Server, Azure SQL Database, Azure SQL Managed Instance, Amazon RDS for SQL Server and Cloud SQL for SQL Server.

In the e-commerce scenario, Payments uses it.

## Quick start

Reference `Sinew.Store.SqlServer` (or `Sinew.Store.EntityFrameworkCore` with EF Core; see [EF Core](/guide/stores/entity-framework-core)).

```csharp
builder.Services.AddSinew(o =>
{
    o.UseSqlServer(connectionStringName: "Payments", store =>
    {
        store.Schema = "sinew";
        store.Migrations = StoreMigrations.Validate;
    });
    o.AddTransport("commands", t => t.UseAzureServiceBus("ServiceBus"));
    o.Route("payments.*").To("commands");
});
```

```json
{
  "ConnectionStrings": {
    "Payments": "Server=tcp:payments-sql.database.windows.net;Database=payments;Authentication=Active Directory Default;Encrypt=True"
  },
  "Sinew": {
    "Store": { "Provider": "SqlServer", "ConnectionStringName": "Payments" },
    "Relay": { "Mode": "Signal", "BatchSize": 100, "Shards": 4 }
  }
}
```

With Dapper or ADO.NET, inject `ISqlServerUnitOfWork` for the open connection and transaction:

```csharp
public sealed class AuthorizePaymentHandler(
    IPaymentGateway gateway, ISqlServerUnitOfWork uow, IMessageContext message, IDispatcher dispatcher)
    : ICommandHandler<AuthorizePayment>
{
    public async ValueTask HandleAsync(AuthorizePayment cmd, CancellationToken ct)
    {
        var auth = await gateway.AuthorizeAsync(cmd.OrderId, cmd.Amount, message.IdempotencyKey, ct);

        await uow.Connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO dbo.Authorizations (OrderId, GatewayId, Amount, AuthorizedAt) VALUES (@OrderId, @GatewayId, @Amount, SYSUTCDATETIME());",
            new { cmd.OrderId, GatewayId = auth.Id, cmd.Amount }, uow.Transaction, cancellationToken: ct));

        await dispatcher.PublishAsync(new PaymentAuthorized(cmd.OrderId, auth.Id), ct);
    }
}
```

## Install and migrate the schema

```bash
# Apply pending framework migrations (needs ALTER/CREATE rights on the schema)
dotnet sinew store migrate --provider SqlServer --connection "$PAYMENTS_DB_OWNER"

# Generate an idempotent script for review or a DACPAC/Flyway pipeline
dotnet sinew store script --provider SqlServer --output sinew-sqlserver.sql
dotnet sinew store script --provider SqlServer --from 3 --output sinew-v3-to-latest.sql
```

Scripts are idempotent and additive, and never need downtime. With `Migrations = Validate` the host refuses to start against an older schema and prints the command to run.

Run the application with a database user that has DML rights on the `sinew` schema and no DDL rights:

```sql
CREATE USER [payments-app] FROM EXTERNAL PROVIDER;    -- managed identity on Azure SQL
GRANT SELECT, INSERT, UPDATE, DELETE, EXECUTE ON SCHEMA::sinew TO [payments-app];
```

## Key columns

The full DDL is in [message store schema](/design/message-store-schema). SQL Server needs one design difference from PostgreSQL: it sorts `uniqueidentifier` values by their last bytes first, so UUIDv7 IDs are not in time order in a SQL Server index. The outbox is therefore clustered on a `bigint` sequence, and the message ID has its own unique index.

| Table | Key columns | Notes |
|---|---|---|
| `outbox` | `seq` (bigint identity), `shard`, `tenant_id`, `message_id`, `status`, `due_at`, `lease_owner`, `lease_until`, `fencing_token`, `created_at` | Clustered on `(created_at, seq)` partitioned by day; filtered index `(shard, seq) WHERE status = 0`; unique `(tenant_id, message_id)` |
| `scheduled_message` | `tenant_id`, `message_id`, `due_at` | Moved into `outbox` when due |
| `inbox` | `tenant_id`, `consumer`, `message_id`, `payload_hash`, `processed_at` | Primary key leads with `tenant_id` |
| `offset_checkpoint` | `consumer`, `topic`, `partition`, `watermark`, `completed` | |
| `idempotency_receipt` | `tenant_id`, `caller`, `route`, `client_key`, `request_hash`, `expires_at` | |
| `saga_state`, `quarantine`, `parked_message`, `lease`, `cdc_checkpoints` | `tenant_id` leads tenant-owned keys | |

## Claim query (signal mode)

One relay owns each shard through a lease and claims batches with `UPDLOCK, READPAST, ROWLOCK`, so it skips rows another worker holds instead of waiting on them:

```sql
WITH next AS (
    SELECT TOP (@batch_size) *
    FROM sinew.outbox WITH (UPDLOCK, READPAST, ROWLOCK)
    WHERE shard = @shard AND status = 0 AND due_at <= SYSUTCDATETIME()
    ORDER BY seq
)
UPDATE next
SET status = 1,
    lease_owner = @owner,
    lease_until = DATEADD(SECOND, @lease_seconds, SYSUTCDATETIME()),
    fencing_token = @fencing_token
OUTPUT inserted.tenant_id, inserted.message_id, inserted.message_type, inserted.destination,
       inserted.ordering_key, inserted.headers, inserted.payload;
```

After the broker acknowledges, the relay marks the batch sent with a table-valued parameter, guarded by the fencing token:

```sql
UPDATE o SET status = 2, sent_at = SYSUTCDATETIME()
FROM sinew.outbox AS o
JOIN @sent AS s ON s.message_id = o.message_id AND s.tenant_id = o.tenant_id
WHERE o.fencing_token = @fencing_token;
```

`ORDER BY seq` is commit-order within a shard, and a key always hashes to the same shard, so per-key order holds.

## CDC

SQL Server CDC reads the transaction log with a capture job and writes change tables. The relay reads inserts from the change table and checkpoints its LSN. The hot table sees only the insert.

**Latency is the trade-off.** Capture polls every 5 s by default on SQL Server and Managed Instance. On Azure SQL Database, a built-in scheduler runs capture on a fixed 20 s schedule with no SLA. If Payments needs sub-second delivery at T3, keep partitioned signal relays (raise `Relay:Shards`) instead.

### Enable CDC on your offering

| Offering | Enable on the database | Notes |
|---|---|---|
| SQL Server (self-managed) | `EXEC sys.sp_cdc_enable_db;` (sysadmin) | Needs SQL Server Agent running; tune `@pollinginterval` with `sys.sp_cdc_change_job` |
| Azure SQL Managed Instance | `EXEC sys.sp_cdc_enable_db;` | Agent available; same as SQL Server |
| Azure SQL Database | `EXEC sys.sp_cdc_enable_db;` (db_owner) | No Agent; fixed 20 s scheduler; check that your service tier supports CDC |
| Amazon RDS for SQL Server | `EXEC msdb.dbo.rds_cdc_enable_db 'payments';` | Then enable tables as below; check the capture job after a Multi-AZ failover |
| Cloud SQL for SQL Server | `EXEC msdb.dbo.gcloudsql_cdc_enable_db 'payments';` | Then enable tables as below |

Then enable the outbox table. `store migrate` does this when the relay is configured for CDC:

```sql
EXEC sys.sp_cdc_enable_table
    @source_schema = N'sinew',
    @source_name   = N'outbox',
    @role_name     = N'sinew_relay',
    @capture_instance = N'sinew_outbox',
    @supports_net_changes = 0,
    @allow_partition_switch = 1;
```

`@allow_partition_switch = 1` is required for partition-based cleanup (below).

### Configure the relay

```json
{
  "Sinew": {
    "Relay": {
      "Mode": "Cdc",
      "BatchSize": 500,
      "Cdc": { "CaptureInstance": "sinew_outbox", "PollDelay": "00:00:01" }
    }
  }
}
```

The relay reads inserts (`__$operation = 2`) with `cdc.fn_cdc_get_all_changes_sinew_outbox(@from_lsn, @to_lsn, N'all')`, sends them, and stores the last acknowledged LSN in `sinew.cdc_checkpoints`. A crash re-sends from that LSN; consumers drop the duplicates.

### Retention and schema changes

- The CDC cleanup job keeps changes for 3 days by default (`@retention = 4320` minutes). If the relay is down longer, the relay notices the gap (its checkpoint is below `sys.fn_cdc_get_min_lsn`) and runs a catch-up pass over outbox rows with `seq` above its last sent position. Keep outbox partitions longer than CDC retention so the catch-up has data.
- CDC captures the column list at enable time. When a framework migration changes the outbox, `store migrate` creates a second capture instance, the relay switches at an LSN boundary, and the old instance is dropped. SQL Server allows two capture instances per table, so never add a third by hand.

## Row-level security for tenancy

Framework tables are filtered by `tenant_id` by the framework. Protect business tables with a security policy that reads `SESSION_CONTEXT`:

```sql
CREATE SCHEMA security;
GO
CREATE FUNCTION security.fn_tenant_predicate(@tenant_id nvarchar(64))
RETURNS TABLE
WITH SCHEMABINDING
AS RETURN
    SELECT 1 AS allowed
    WHERE @tenant_id = CAST(SESSION_CONTEXT(N'sinew.tenant_id') AS nvarchar(64));
GO
CREATE SECURITY POLICY security.tenant_isolation
    ADD FILTER PREDICATE security.fn_tenant_predicate(TenantId) ON dbo.Authorizations,
    ADD BLOCK  PREDICATE security.fn_tenant_predicate(TenantId) ON dbo.Authorizations AFTER INSERT,
    ADD BLOCK  PREDICATE security.fn_tenant_predicate(TenantId) ON dbo.Authorizations AFTER UPDATE
    WITH (STATE = ON);
```

With `Isolation.RowLevelSecurity`, the store runs this when it opens a connection for a unit of work or a query:

```sql
EXEC sp_set_session_context @key = N'sinew.tenant_id', @value = @tenant, @read_only = 1;
```

`@read_only = 1` stops later code on the same session from changing the tenant. The connection pool resets the session before reuse, which clears the value. If the value is missing, the predicate matches nothing, so the query sees no rows.

The policy applies to every user, but a user who can `ALTER` the policy can turn it off. Do not run the application as `db_owner`.

## Partitioning and cleanup

Framework tables use a daily partition function on their time column. A retention worker (on the instance holding the `retention` lease) runs the sliding window: `SPLIT` a partition seven days ahead, `SWITCH` the oldest eligible partition out to a staging table, `TRUNCATE` the staging table, and `MERGE` the empty boundary.

`TRUNCATE TABLE` is not allowed on a CDC-enabled table, which is why cleanup always switches the partition out first. The outbox partition is eligible only when it is older than two days, behind the relay checkpoint and, in signal mode, has no unsent rows.

| Table | Eligible for cleanup |
|---|---|
| `outbox` | Older than 2 days, behind the relay checkpoint, no unsent rows |
| `inbox` | Older than `Dedupe:RetentionDays` + 1 |
| `idempotency_receipt` | Expired |
| `quarantine` | Older than `Quarantine:RetentionDays` |

## Performance tuning

| Lever | Guidance |
|---|---|
| `READ_COMMITTED_SNAPSHOT` | Turn it on for the database. Business reads stop blocking on outbox writes; the claim query still takes update locks because of its hints |
| Last-page insert contention | The `seq` index is created with `OPTIMIZE_FOR_SEQUENTIAL_KEY = ON` (SQL Server 2019 and later, Azure SQL) |
| Lock escalation | Framework tables use `LOCK_ESCALATION = AUTO`, so escalation stops at the partition |
| `Relay:Shards` | Signal mode scales by shards; each shard has one lease. This is the way to stay sub-second at T3 on SQL Server |
| Batch handlers | Inbox rows are written with one table-valued parameter per batch |
| Connection pools | Budget `Max Pool Size` across instances; the relay holds one connection per owned shard |
| Accelerated database recovery | On by default in Azure SQL; reduces long-rollback impact after a crash |

## Troubleshooting

| Symptom | Likely cause | Check | Fix |
|---|---|---|---|
| Startup fails: schema older than package | Migrations not run | Error text | `dotnet sinew store migrate` |
| Oldest outbox age growing (signal) | Broker throttling, stuck lease, missing filtered index | Relay logs; `lease`; actual execution plan | Restore broker; rebuild index; add shards |
| CDC delivery takes 20 s | Azure SQL Database fixed scheduler | Expected | Use signal mode with shards if you need less |
| No changes reach the relay (CDC) | Agent stopped, or capture job missing after failover | `sys.dm_cdc_log_scan_sessions`; `msdb.dbo.cdc_jobs` | Start Agent; recreate jobs per your offering |
| Relay reports a CDC gap | Relay down longer than CDC retention | Relay logs | Catch-up runs automatically; raise CDC retention |
| `Cannot truncate table ... enabled for Change Data Capture` | Manual cleanup attempted | — | Use the retention worker or partition switch |
| Rows missing after enabling RLS | Tenant not set on the session | `SELECT SESSION_CONTEXT(N'sinew.tenant_id')` | Resolve the tenant at the entry adapter |
| Deadlocks between claims and inserts | Claim without the filtered index scans the clustered index | Deadlock graph | Ensure the filtered index exists and is used |

## Testing

Run integration tests against SQL Server in a container with the store conformance kit. Test the CDC path with a database that has CDC enabled and Agent running; expect several seconds of latency in assertions, and use `host.ExecuteAndWaitAsync` rather than fixed delays.

## Related

- [Message stores](/guide/stores/)
- [EF Core](/guide/stores/entity-framework-core)
- [PostgreSQL](/guide/stores/postgresql)
- [CDC relay](/guide/hyperscale/cdc-relay)
- [Multi-tenancy](/guide/multi-tenancy)
- [Message store schema](/design/message-store-schema)
