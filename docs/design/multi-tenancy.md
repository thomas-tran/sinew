# Multi-tenancy design

Sinew serves many tenants from one codebase, with the isolation model chosen per tenant by a tenant catalog. In the e-commerce marketplace each seller is a tenant: thousands of small sellers share a database, mid-size sellers get a schema, and a few large brands get their own database, region and keys. This page specifies how the tenant is resolved, carried, enforced in every store, scheduled fairly, and moved between models.

## Responsibilities

- Resolve the tenant at every entry adapter and carry it in `ICallerContext` and the envelope.
- Look up the tenant's isolation model, store, region, broker, key, weight and limits in the catalog, with bounded caching.
- Resolve `IUnitOfWork`, `IMessageStore` and EF Core `DbContext` per tenant within connection-pool budgets.
- Enforce isolation in each store: row-level security, schemas, separate databases, hierarchical partition keys, key prefixes.
- Include the tenant in every framework key: idempotency receipts, dedupe records, ordering keys, saga correlation, leases.
- Schedule relays and consumers fairly across tenants.
- Run onboarding, offboarding and tenant moves as audited operator workflows.

## Non-goals

- Tenant management UI or billing.
- Cross-tenant queries. Reporting across tenants belongs in an analytics store fed by events.
- Per-tenant code variations. Feature flags are application concerns.

## Context

Tenancy cuts across the pipeline ([caller identity and access](/design/caller-identity-and-access)), the [relay](/design/relay), the [consumer host](/design/consumer-host) and every store adapter. User-facing configuration is in [multi-tenancy](/guide/multi-tenancy). Architecture section 7.13 defines the models.

| Model | Isolation | Store mechanism |
|---|---|---|
| Shared | Logical, enforced by the database | `tenant_id` leads every framework key; row-level security on business tables (PostgreSQL, SQL Server); hierarchical partition key (Cosmos DB); key prefix (DynamoDB) |
| Schema per tenant | Per-schema permissions | One schema per tenant (PostgreSQL, SQL Server) |
| Database per tenant | Separate data, backups, keys, region | Catalog holds the connection and region |
| Cell per tenant group | Separate compute, brokers, databases | Tenant to cell mapping ([cells and regions](/guide/hyperscale/cells-and-regions)) |

## Data structures and contracts

### Catalog

The catalog lives in a control-plane database, separate from tenant data. PostgreSQL layout (SQL Server is equivalent):

```sql
CREATE TABLE sinew.tenant_catalog (
    tenant_id       text        PRIMARY KEY,
    status          text        NOT NULL,   -- Provisioning | Active | Suspended | Moving | Offboarding | Deleted
    model           text        NOT NULL,   -- Shared | SchemaPerTenant | DatabasePerTenant | Cell
    isolation       text        NOT NULL,   -- RowLevelSecurity | Schema | Database
    store_binding   text        NULL,       -- connection string name or secret reference, never a secret
    schema_name     text        NULL,
    region          text        NOT NULL,
    cell            text        NULL,
    broker_binding  text        NULL,       -- transport name override (namespace, vhost, cluster)
    key_ref         text        NULL,       -- Key Vault, AWS KMS or Cloud KMS key identifier
    weight          integer     NOT NULL DEFAULT 1,
    limits          jsonb       NOT NULL DEFAULT '{}',   -- rate limits, concurrency caps, quotas
    version         bigint      NOT NULL DEFAULT 1,
    updated_at      timestamptz NOT NULL DEFAULT now()
);
```

```csharp
public interface ITenantCatalog
{
    ValueTask<TenantDescriptor?> GetAsync(string tenantId, CancellationToken ct);
    IAsyncEnumerable<TenantDescriptor> ListAsync(TenantQuery query, CancellationToken ct);   // relay and operator use
    ValueTask<long> GetChangeVersionAsync(CancellationToken ct);                              // max(version), for invalidation
}

public sealed record TenantDescriptor(
    string TenantId, TenantStatus Status, TenancyModel Model, Isolation Isolation,
    string? StoreBinding, string? Schema, string Region, string? Cell, string? BrokerBinding,
    string? KeyRef, int Weight, TenantLimits Limits, long Version);
```

`SqlTenantCatalog` is the default implementation; teams can supply their own (for example backed by a configuration service).

### Caching

| Rule | Value |
|---|---|
| Positive entries | Cached per instance for `Tenancy:CacheTtl` (60 s) |
| Negative entries (unknown tenant) | Cached for `Tenancy:NegativeCacheTtl` (10 s), which blunts enumeration floods |
| Invalidation | Polls `GetChangeVersionAsync` every `Tenancy:ChangePollInterval` (5 s); PostgreSQL catalogs also `LISTEN` on a change channel. A higher version evicts the changed entries |
| Upper bound on staleness | `CacheTtl`, which every protocol below treats as the **cache barrier** |

## Algorithms

### Resolution pipeline

Per entry adapter:

1. Run the configured `ITenantResolver` sources in order (`TenantSource.Claim("tid")`, `Header`, `Subdomain()`, `Route`, `ApiKey`). The first non-empty value wins.
2. If `Tenancy:RejectOnConflict` is on (default) and a later source yields a different non-empty value, reject with `TenantConflict` (403). This stops a header from contradicting a verified claim.
3. Header sources are honoured only for `Service` callers; for users the tenant must come from a verified claim, the subdomain or the route.
4. Look up the catalog. Unknown, `Suspended`, `Offboarding` (for new work) or `Deleted`: 404 on HTTP, so tenant existence is not revealed; quarantine `TenantNotAllowed` on messages. `Moving`: 503 with `Retry-After` on HTTP, `RetryLater` on messages.
5. Check that the caller may act for the tenant: a user's tenant claim must match; a workload identity must have the tenant in its allowed scope.
6. Set `ICallerContext.Tenant`. `dispatcher.ForTenant(id)` can override it only for `System` callers and is always audited.

The consumer host does the same with the envelope's tenant extension (validation step 6 in [consumer host](/design/consumer-host)).

### Store and DbContext resolution

- `ITenantStoreFactory` returns `IUnitOfWork`, `IMessageStore`, `IDedupeStore`, `IIdempotencyStore`, `ISagaStore` and `IQuarantineStore` bound to the tenant's descriptor, once per DI scope (request or message).
- EF Core: the generated registration wraps `IDbContextFactory<TDbContext>` so each context gets the tenant's connection (database per tenant), its search path or default schema (schema per tenant), or the shared connection plus a tenant setting (shared).
- **Shared model.** The unit of work sets the tenant at the start of each transaction:
  - PostgreSQL: `SELECT set_config('sinew.tenant_id', @tenant, true)` (transaction-local, safe with transaction-mode poolers).
  - SQL Server: `EXEC sp_set_session_context @key = N'tenant_id', @value = @tenant, @read_only = 1` (cleared by `sp_reset_connection` when the connection returns to the pool).
- Framework queries always include `tenant_id` as the leading key column, independent of row-level security.

### Connection pool budgets

Database clients create one pool per distinct connection string. With database per tenant, unbounded pools exhaust database servers. The budget:

| Budget | Default | Enforcement |
|---|---|---|
| Max pool size per tenant database, per instance | 10 | Connection string `Maximum Pool Size` set by the factory |
| Idle connection lifetime | 60 s | `Connection Idle Lifetime` (Npgsql), pool pruning (SqlClient) |
| Total open connections per instance, all tenant databases | 200 | A framework semaphore around connection opening; when exhausted, consumers apply back-pressure and HTTP requests are shed as overloaded |
| Relay connections per instance | `Relay:Tenancy:MaxConcurrentSources` (32) | Relay scheduler |

Server side, the sum across instances must stay below the server's connection limit. Large tenant counts on one server should use a pooler (PgBouncer in transaction mode, RDS Proxy) or Azure SQL elastic pools. `LISTEN` needs a session, so the relay's notification listener uses a direct connection, one per database server rather than per tenant database where the server supports it.

### Relay and consumers across tenant databases

- One relay source per tenant database, with shard leases `relay:{database}:{shard}`. The two-level scheduler (hot, warm, idle, failing states; deficit round robin weighted by catalog weight) is specified in [relay](/design/relay#multi-tenant-relay-scheduling). A failing tenant database backs off alone.
- Consumers use weighted fair queueing across tenants and a per-tenant concurrency cap, with the catalog weight and `limits`.
- **Dedupe strategy rule:** a consumer whose tenants live in different databases uses the inbox (or business-key) strategy. Offset checkpoints are per partition, and one partition's messages would then commit into many databases, so the watermark could not be stored atomically with every effect. Startup rejects offset checkpoints on routes that span tenant databases.

### CDC limits

CDC needs one change stream per database:

- PostgreSQL: one logical replication slot per database. `max_replication_slots` and `max_wal_senders` both default to 10, and each slot retains WAL while its reader is behind.
- SQL Server: capture and cleanup jobs per database.
- Cosmos DB: one change feed processor per container (a shared container serves many tenants with one processor).

So the shared model works well with CDC (one stream for many tenants), while database per tenant at large tenant counts uses signal mode. Startup warns when the number of CDC sources on one server exceeds `Relay:Cdc:MaxSourcesPerServer` (8).

### Per-tenant brokers

- Default: a shared broker with the tenant in the envelope.
- Optional: `broker_binding` names a transport configuration (Service Bus namespace, RabbitMQ vhost, Kafka cluster) for the tenant. The relay sends the tenant's rows through it, and the consumer host creates receivers for it.
- Transport instances for tenant bindings are created lazily and cached, up to `Tenancy:MaxTenantTransports` (50), with idle disposal after 10 minutes.
- A topic per tenant is avoided, because topic counts explode (the deferred MQTT adapter is the planned exception).

### Row-level security

Business tables in the shared model. PostgreSQL:

```sql
ALTER TABLE orders ENABLE ROW LEVEL SECURITY;
ALTER TABLE orders FORCE ROW LEVEL SECURITY;          -- applies to the table owner too

CREATE POLICY tenant_isolation ON orders
    USING      (tenant_id = current_setting('sinew.tenant_id', true))
    WITH CHECK (tenant_id = current_setting('sinew.tenant_id', true));
```

`current_setting(..., true)` returns null when no tenant is set, so a connection without a tenant sees no rows (fail closed). The application role must not have `BYPASSRLS`.

SQL Server:

```sql
CREATE SCHEMA security;
GO
CREATE FUNCTION security.fn_tenant_predicate(@tenant_id nvarchar(64))
    RETURNS TABLE WITH SCHEMABINDING
AS RETURN
    SELECT 1 AS allowed
    WHERE @tenant_id = CAST(SESSION_CONTEXT(N'tenant_id') AS nvarchar(64));
GO
CREATE SECURITY POLICY security.tenant_policy
    ADD FILTER PREDICATE security.fn_tenant_predicate(tenant_id) ON dbo.orders,
    ADD BLOCK  PREDICATE security.fn_tenant_predicate(tenant_id) ON dbo.orders AFTER INSERT,
    ADD BLOCK  PREDICATE security.fn_tenant_predicate(tenant_id) ON dbo.orders AFTER UPDATE
    WITH (STATE = ON);
```

Framework tables use tenant-leading keys and framework-issued queries; the relay connects with a separate role limited to the framework schema, because it reads every tenant's outbox rows in a shared database. Cross-tenant leakage tests cover both layers.

### Cosmos DB hierarchical partition keys

- Containers use a hierarchical partition key such as `/tenantId` then `/customerId` (up to three levels).
- Queries with the tenant prefix are routed only to the physical partitions holding that tenant, and a large tenant can grow past a single logical partition's size limit.
- Transactional batches require the full key, so the transaction scope is one (tenant, customer). The order, its idempotency receipt and its outbox documents share that full key (architecture 7.6: 100 operations and 2 MB per batch).
- The change feed of the shared container serves all tenants in CDC mode.

### DynamoDB key prefixing

- Partition keys are prefixed: `{tenant}#ORDER#{orderId}`, `{tenant}#ob#{bucket}` for outbox items, `{tenant}#inbox#{consumer}` for dedupe items.
- Where tenants get scoped credentials, IAM policies restrict access with a condition on `dynamodb:LeadingKeys` derived from a tenant session tag.
- `TransactWriteItems` allows up to 100 items and 4 MB, shared by business items and outbox items.

### Per-tenant keys

- `key_ref` names the tenant's key-encryption key. `[Encrypted]` payloads and claim-check blobs use AES-256-GCM data keys wrapped by that key, with the tenant in the associated data, so a ciphertext cannot be replayed under another tenant ([security](/design/security)).
- Unwrapped data keys are cached per tenant for `Tenancy:DataKeyCacheTtl` (5 min).
- Destroying the key at offboarding makes the tenant's encrypted messages, backups and blobs unreadable (crypto-shredding), after the provider's deletion waiting period (AWS KMS: 7 to 30 days; Key Vault: soft-delete retention).

### Onboarding and offboarding

Both are sagas run by an operator service, with `System` callers and full audit.

**Onboarding:** `Requested` → `Provisioning` (create database or schema through an infrastructure hook) → `Migrating` (`store migrate` for framework tables, then business migrations) → `Registering` (catalog row `Active`, keys created, broker binding verified) → `Active`. Each step is a command with an idempotency key; a failure compensates by removing what the earlier steps created.

**Offboarding:** `Suspended` (new work rejected; relay keeps sending) → `DrainingOutbox` (wait until the tenant has no ready outbox rows) → `Exporting` → `Retained` (scheduled deletion after the contractual retention) → `Deleting` (data, schema or database) → `Shredded` (key destroyed) → catalog `Deleted` (row kept for audit).

### Tenant moves

Moving a seller from shared to dedicated (or between regions) without code changes:

1. Set status `Moving` (catalog version increments; change notification sent).
2. **Cache barrier:** wait `CacheTtl` plus the longest handler timeout, so no instance can still commit for the tenant on stale information. During this window HTTP returns 503 with `Retry-After`, consumers return `RetryLater`, and scheduled-message promotion skips the tenant.
3. Pause the tenant's relay source. Drain its ready outbox rows if the broker is reachable within `Tenancy:Move:DrainTimeout`; otherwise copy them in step 4 with claims cleared.
4. Copy business data **and** framework tables: inbox and business-key dedupe records, idempotency receipts, saga state and tombstones, scheduled and parked messages, quarantine, and any unsent outbox rows.
5. Verify row counts and checksums per table.
6. Switch the catalog entry (store binding, region) and increment the version.
7. Cache barrier again.
8. Set status `Active`; the relay source starts on the new database.
9. Keep the source copy read-only for `Tenancy:Move:SourceRetention`, then delete it.

Invariants: at any moment at most one database accepts writes for a tenant; dedupe records, receipts and saga state move with the data, so a message or API retry processed before the move is still recognized after it.

## Concurrency and failure analysis

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Forged tenant header from a user | Header honoured only for `Service` callers; conflict check | 403 `TenantConflict` | Tenant comes from verified sources |
| Forged tenant in an envelope | Workload's allowed-tenant scope | Quarantine `TenantNotAllowed` | Consumers serve only their tenants |
| Connection without tenant setting | RLS returns no rows | Query fails or returns nothing | Fail closed |
| Stale catalog cache during a move | Cache barrier | Writes blocked until barrier passes | One writable database per tenant |
| Tenant database down | Relay and consumer errors for that source | Source backs off to 5 min; others continue | Tenant failures are isolated |
| Pool exhaustion | Connection semaphore saturated | Back-pressure and shedding | Database server limits respected |
| Too many CDC slots | Startup warning; slot retention metric | Use signal mode for those databases | No WAL exhaustion |
| Move interrupted mid-copy | Saga step failure | Resume or roll back; source still authoritative until step 6 | No split-brain writes |
| Offboarded tenant's late message | Catalog status `Deleted` | Quarantine `TenantNotAllowed` | No writes after deletion |

## Performance considerations

- Catalog lookups are in-memory after the first hit; the cache is a `ConcurrentDictionary` with version stamps.
- RLS predicates must be supported by indexes that lead with `tenant_id`.
- Setting the tenant costs one statement per transaction in the shared model; it is batched with the first command where the driver allows.
- Weighted fair queueing costs O(log T) per dispatch for T tenants with ready work.

## Configuration

| Key (`Sinew:Tenancy:*`) | Default | Notes |
|---|---|---|
| `CacheTtl` | 60 s | Also the cache barrier |
| `NegativeCacheTtl` | 10 s | |
| `ChangePollInterval` | 5 s | |
| `RejectOnConflict` | `true` | |
| `MaxPoolSizePerDatabase` | 10 | |
| `MaxConnectionsPerInstance` | 200 | |
| `MaxTenantTransports` | 50 | |
| `DataKeyCacheTtl` | 5 min | |
| `Move:DrainTimeout` | 5 min | |
| `Move:SourceRetention` | 7 days | |
| `Metrics:TopTenants` | 50 | Cardinality guard: top N plus `other` |

## Observability

All framework metrics carry a `tenant` tag limited to the top `Metrics:TopTenants` tenants by volume, with the rest reported as `other`. Tenancy-specific signals:

| Metric | Type | Meaning |
|---|---|---|
| `sinew.tenancy.resolution.failures` | Counter | Tag `reason`: unknown, suspended, conflict, not-allowed |
| `sinew.tenancy.catalog.cache_hit_ratio` | Gauge | |
| `sinew.tenancy.connections` | Gauge | Open connections per instance |
| `sinew.tenancy.move.duration` | Histogram | Per step |
| `sinew.tenancy.sources` | Gauge | Relay sources by state |

Catalog changes, `ForTenant` calls, moves, onboarding and offboarding steps are audited ([security](/design/security)).

## Testing

- The test host runs several tenants: `TestCaller.Tenant("seller-42")`.
- Conformance case CK-S13 (cross-tenant leakage) runs for every store: tenant A cannot read, update, dedupe against or claim tenant B's rows, with and without RLS ([testing strategy](/design/testing-strategy)).
- Simulation of a tenant move under load with stale caches: no write reaches the old database after step 2, and no duplicate effect occurs after step 8.
- Resolution tests for every source and the conflict rule.

## Open questions

- Whether the cache barrier should be replaced by a database-level write fence (for example a fence row checked by an RLS block predicate) for moves out of the shared model.
- Schema-per-tenant at very high schema counts: catalog bloat in PostgreSQL and migration time.
- Whether per-tenant brokers should support Kafka share groups for tenant-level work queues.
