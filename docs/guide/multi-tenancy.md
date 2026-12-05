# Multi-tenancy

Multi-tenancy lets one codebase serve many tenants with the isolation each one needs. In the marketplace, every seller is a tenant: thousands of small sellers share a database, a few hundred mid-size sellers get a schema each, and a handful of large brands get their own database, keys and region. A **tenant catalog** records each tenant's model, and the framework resolves the tenant on every request and message, isolates its data and messages, and keeps one tenant from starving the others.

Feature code does not change between models. A seller can move from shared to dedicated without a deployment.

## Quick start

```csharp
builder.Services.AddSinew(o =>
{
    o.UsePostgreSql(connectionStringName: "Orders");
    o.Tenancy(t =>
    {
        t.ResolveFrom(TenantSource.Claim("tid"), TenantSource.Subdomain());   // first match wins
        t.Catalog<SqlTenantCatalog>();     // per tenant: model, connection, region, key, limits, status
        t.Default(TenancyModel.Shared, Isolation.RowLevelSecurity);
    });
});
```

```json
{
  "ConnectionStrings": {
    "Orders": "Host=orders-db;Database=orders;Username=orders_app",
    "Tenants": "Host=platform-db;Database=tenants;Username=tenant_reader"
  },
  "Sinew": {
    "Tenancy": {
      "CatalogConnectionStringName": "Tenants",
      "CatalogCacheDuration": "00:00:30",
      "TopTenantsInMetrics": 20
    }
  }
}
```

Handlers stay tenant-unaware. `PlaceOrderHandler` from the [durable messaging page](/guide/durability/) works unchanged: the tenant comes from the caller, the store isolates the order rows, and `OrderPlaced` carries the tenant in its envelope. Code that needs the tenant reads `ICallerContext.Tenant` or `IMessageContext.Tenant`.

## Tenancy models

| Model | Isolation | How the store works | Marketplace use |
|---|---|---|---|
| `Shared` | Logical, enforced by the database | One database. `tenant_id` leads every framework table key. PostgreSQL and SQL Server use row-level security on business tables. Cosmos DB uses the tenant as the first level of a hierarchical partition key. DynamoDB prefixes partition keys with the tenant | Long tail of small sellers |
| `SchemaPerTenant` | Per-schema permissions | One schema per tenant on PostgreSQL or SQL Server | Hundreds of mid-size sellers |
| `DatabasePerTenant` | Separate data, backups, keys and region | The catalog gives each tenant's connection and region | Large brands, regulated tenants |
| `Cell` | Separate compute, brokers and databases | Tenant → cell mapping | The largest tenants; data residency |

Models can be mixed in one service. The default applies to tenants whose catalog entry does not say otherwise.

| `Isolation` value | Used with | Meaning |
|---|---|---|
| `RowLevelSecurity` | `Shared` on PostgreSQL, SQL Server | The store sets the tenant on each transaction; database policies filter rows |
| `PartitionKey` | `Shared` on Cosmos DB, DynamoDB | Tenant is the first partition key level or prefix |
| `Schema` | `SchemaPerTenant` | The store selects the tenant's schema per transaction |
| `Database` | `DatabasePerTenant`, `Cell` | The store connects to the tenant's database |

## The tenant catalog

The catalog is the source of truth for each tenant. It implements `ITenantCatalog`:

```csharp
public interface ITenantCatalog
{
    ValueTask<TenantDescriptor?> FindAsync(string tenantId, CancellationToken ct);
    IAsyncEnumerable<TenantDescriptor> ListAsync(CancellationToken ct);
}
```

| `TenantDescriptor` field | Example | Used for |
|---|---|---|
| `Id` | `seller-42` | Every key the framework writes |
| `Model` | `DatabasePerTenant` | Store resolution |
| `ConnectionSecret` | `kv://shop-kv/secrets/orders-seller-42` | Tenant database connection (a secret reference, never the string itself) |
| `Schema` | `t_seller_42` | Schema-per-tenant |
| `Region`, `Cell` | `australiaeast`, `cell-au-2` | Residency and cell routing |
| `KeyId` | Key Vault, KMS or Cloud KMS key | Per-tenant encryption |
| `Limits` | weight 4, 500 req/s, 32 concurrent | Admission quotas and consumer fairness |
| `Transports` | `{ "events": "Kafka-BrandX" }` | Per-tenant broker overrides |
| `Status` | `Active`, `Suspended`, `Moving`, `Offboarding` | Lifecycle |

Built-in catalogs: `SqlTenantCatalog` (a table in a platform database, read by `CatalogConnectionStringName`) and `ConfigurationTenantCatalog` (appsettings, for development and small fixed sets). Implement `ITenantCatalog` yourself to read from an existing tenant service.

Catalog entries are cached for `CatalogCacheDuration` (30 s by default). A change made through the operator workflows below is pushed to every instance immediately with `BroadcastToInstancesAsync(new TenantCatalogChanged(tenantId))`; the cache duration is the backstop if that broadcast is missed.

## Resolving the tenant

Each entry adapter resolves the tenant with `ITenantResolver`, using the sources you configure, in order:

| Source | Example | Typical entry |
|---|---|---|
| `TenantSource.Claim("tid")` | `tid` claim in the access token | HTTP, MCP tools |
| `TenantSource.Header("x-tenant")` | Header set by a trusted gateway | HTTP behind an API gateway |
| `TenantSource.Subdomain()` | `seller-42.shop.example` | Storefront |
| `TenantSource.Route("tenant")` | `/sellers/{tenant}/orders` | Seller portal |
| `TenantSource.ApiKey()` | API key mapped to a tenant | Partner integrations |

```csharp
// Custom resolver: map a seller's custom domain through the catalog
public sealed class CustomDomainResolver(IDomainMap domains) : ITenantResolver
{
    public ValueTask<string?> ResolveAsync(TenantResolutionContext context, CancellationToken ct) =>
        domains.FindTenantAsync(context.HttpContext?.Request.Host.Host, ct);
}

o.Tenancy(t => t.ResolveFrom(TenantSource.Claim("tid"), TenantSource.Custom<CustomDomainResolver>()));
```

Rules:

- **Identity first.** Prefer the claim. Headers and route values are only trustworthy behind a gateway that sets them, and the tenant must still agree with the caller's identity: a user from `seller-7` with a request for `seller-42` is denied by the access policy.
- **Unknown or suspended tenants** get 404 on HTTP (not 403, so tenant IDs cannot be probed) and quarantine with reason `UnknownTenant` on messages.
- **Messages carry the tenant** as an envelope extension. The consumer host checks it against the tenants its workload identity may serve. A forged or out-of-scope tenant is quarantined as `AccessDenied`.
- **System work runs per tenant explicitly.** A background job is a `System` caller with no tenant. To act for one, use `ForTenant`, which only `System` callers may call and which is always audited:

```csharp
public sealed class RebuildBestSellersHandler(ITenantCatalog catalog, IDispatcher dispatcher)
    : ICommandHandler<RebuildBestSellers>
{
    public async ValueTask HandleAsync(RebuildBestSellers cmd, CancellationToken ct)
    {
        await foreach (var tenant in catalog.ListAsync(ct))
        {
            if (tenant.Status != TenantStatus.Active) continue;
            await dispatcher.AsSystem("best-sellers rebuild").ForTenant(tenant.Id)
                .SendAsync(new RebuildTenantBestSellers(), ct);
        }
    }
}
```

## Configuration

| Key (`Sinew:Tenancy:*`) | Default | Meaning |
|---|---|---|
| `CatalogConnectionStringName` | none | Database for `SqlTenantCatalog` |
| `CatalogCacheDuration` | `00:00:30` | Catalog cache backstop |
| `MaxPoolSizePerDatabase` | `20` | Connection pool budget per tenant database, per instance |
| `IdleRelayPollInterval` | `00:00:30` | How often an idle tenant database's relay sweeps |
| `MaxConcurrencyPerTenant` | `16` | Per consumer instance; catalog `Limits` override it |
| `TopTenantsInMetrics` | `20` | Tenants tagged by name in metrics; the rest are `other` |

## Isolation in the store

Every framework key includes the tenant: idempotency receipts, inbox rows, ordering keys and saga correlation. Two sellers who send the same `Idempotency-Key`, or two messages that happen to share an ordering key value, never collide. The store resolves `IUnitOfWork`, `IMessageStore` and EF Core `DbContext` instances per tenant through factories.

### PostgreSQL row-level security

```sql
ALTER TABLE orders ENABLE ROW LEVEL SECURITY;
ALTER TABLE orders FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_isolation ON orders
    USING      (tenant_id = current_setting('sinew.tenant_id', true))
    WITH CHECK (tenant_id = current_setting('sinew.tenant_id', true));
```

The store runs `set_config('sinew.tenant_id', @tenant, true)` at the start of each transaction (transaction-local, so pooled connections never leak it). Details and pitfalls are on the [PostgreSQL page](/guide/stores/postgresql#row-level-security-for-tenancy).

### SQL Server row-level security

```sql
CREATE FUNCTION security.fn_tenant_predicate(@tenant_id nvarchar(64))
RETURNS TABLE WITH SCHEMABINDING
AS RETURN SELECT 1 AS allowed
    WHERE @tenant_id = CAST(SESSION_CONTEXT(N'sinew.tenant_id') AS nvarchar(64));
GO
CREATE SECURITY POLICY security.tenant_isolation
    ADD FILTER PREDICATE security.fn_tenant_predicate(TenantId) ON dbo.Orders,
    ADD BLOCK  PREDICATE security.fn_tenant_predicate(TenantId) ON dbo.Orders AFTER INSERT
    WITH (STATE = ON);
```

The store calls `sp_set_session_context` with `@read_only = 1` when it opens the connection. See the [SQL Server page](/guide/stores/sql-server#row-level-security-for-tenancy).

### Schema per tenant

On PostgreSQL, the store runs `SET LOCAL search_path = t_seller_42, sinew` at the start of each transaction. On SQL Server, it uses schema-qualified names generated per tenant. Framework tables can stay in one shared `sinew` schema (keyed by tenant) or move into each tenant schema; the catalog's `Schema` decides.

With EF Core, the model differs per schema, so the `DbContext` must include the schema in its model cache key:

```csharp
public sealed class TenantSchemaModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) =>
        (context.GetType(), (context as OrdersDb)?.Schema, designTime);
}
```

Schema-per-tenant works well into the hundreds of tenants. Beyond that, catalog metadata, migrations and EF Core model caches grow with the count; prefer `Shared` for the long tail.

### Database per tenant

The catalog gives the tenant's connection secret and region. The store opens a pool per tenant database, capped by `MaxPoolSizePerDatabase`, and evicts idle pools. Budget the total: 200 tenant databases × 20 connections × 10 instances is 40,000 connections, which no database server accepts. Lower the per-database budget, or put PgBouncer in front of each server.

Migrations run per tenant database:

```bash
dotnet sinew store migrate --provider PostgreSql --tenant seller-42
dotnet sinew store migrate --provider PostgreSql --all-tenants --parallel 8
```

**Dedupe on database-per-tenant routes uses the inbox.** An offset checkpoint covers a whole Kafka partition, which holds messages for many tenants, so it cannot commit in any one tenant's database. Startup rejects `OffsetCheckpoint` on routes that serve dedicated-database tenants.

### Cosmos DB and DynamoDB

| Store | Shared model key | Dedicated option |
|---|---|---|
| Cosmos DB | Hierarchical partition key, tenant first: `/tenantId`, `/customerId` | Own container or account |
| DynamoDB | Partition key prefix: `TENANT#seller-42#CUSTOMER#...` | Own tables (`TablePrefix`) or account |

Use `Isolation.PartitionKey`. The framework builds its own document IDs and keys with the tenant; your keys must follow the same pattern. See [Cosmos DB](/guide/stores/cosmos-db#partition-key-design) and [DynamoDB](/guide/stores/dynamodb#item-design).

## Relay per tenant database

Each tenant database has its own outbox, so it needs its own relay worker.

- **One relay worker per tenant database**, spread across instances by leases. Adding instances spreads tenants automatically.
- **Idle tenants are polled less often.** A database with no recent commits is swept every `IdleRelayPollInterval` instead of every `SweepInterval`. A commit on any instance signals the relay for that tenant immediately, so latency stays low for active tenants.
- **A failing tenant database is backed off** without stopping the others. Its oldest-outbox-age metric shows the backlog.

**CDC limits.** CDC needs one change stream per database: one PostgreSQL replication slot, one SQL Server capture job, one Cosmos DB change feed processor. Each slot holds WAL while it is behind, and servers cap the number of slots and WAL senders. Use CDC for a few dozen dedicated databases of large tenants. For database-per-tenant at large tenant counts, use signal mode.

| Tenants with dedicated databases | Relay mode |
|---|---|
| Up to a few dozen, high volume each | CDC per database |
| Hundreds or more | Signal + sweeper, idle polling |
| Shared database | Either; one relay for all its tenants |

## Brokers per tenant

| Option | When | How |
|---|---|---|
| Shared broker, tenant in the envelope | Default | Nothing to configure; consumers check the tenant |
| Broker namespace, vhost or cluster per tenant | Contractual isolation, very large tenants | Catalog `Transports` maps a route's transport to a tenant-specific connection |
| Topic per tenant | Avoid, except on MQTT | Topic counts explode; MQTT topic paths are designed for it |

```json
{
  "id": "brand-x",
  "model": "DatabasePerTenant",
  "transports": { "events": "Kafka-BrandX", "commands": "ServiceBus-BrandX" }
}
```

On Amazon SQS standard queues with tenancy on, the adapter uses the tenant as the message group ID so SQS fair queues reduce noisy-neighbour effects without ordering cost.

## Fairness and quotas

One large seller's flash sale must not starve every other seller.

**At admission (synchronous requests):** per-tenant rate limits and quotas, using the catalog's `Limits` when present.

```csharp
[Access(Policy = "Orders.Place")]
[Transactional, Idempotent]
[Admission(Priority.Critical), RateLimit("per-tenant", PermitsPerSecond = 200)]
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;
```

A tenant over its limit gets 429 with `Retry-After`; other tenants are unaffected. Overload shedding by priority still applies across all tenants.

**In consumers (messages):** weighted fair queueing per tenant, plus a per-tenant concurrency cap. Ready work is served round-robin across tenants in proportion to their weight, so a backlog of 100,000 `OrderPlaced` messages from one brand does not delay a small seller's single order by more than one turn.

```csharp
o.Tenancy(t =>
{
    t.ResolveFrom(TenantSource.Claim("tid"));
    t.Catalog<SqlTenantCatalog>();
    t.Default(TenancyModel.Shared, Isolation.RowLevelSecurity);
    t.Fairness(f =>
    {
        f.DefaultWeight = 1;              // catalog Limits.Weight overrides
        f.MaxConcurrencyPerTenant = 16;   // per consumer instance
    });
});
```

Fairness works inside the keyed scheduler from [partitioned processing](/guide/messaging/partitioning), so per-key order is unaffected. See [admission](/guide/hyperscale/admission) for the overload model.

## Encryption and residency

- **Per-tenant keys.** The catalog's `KeyId` names the tenant's key in Key Vault, AWS KMS or Cloud KMS. `[Encrypted]` payloads and claim-check blobs for that tenant use a data key wrapped by it. Destroying the key makes the tenant's encrypted messages, blobs and backups unreadable (crypto-shredding).
- **Residency.** The tenant's region in the catalog keeps its data and messages there: the store connects to that region's database, the relay uses that region's broker, and claim-check blobs go to that region's bucket. Cells extend this to compute. See [cells and regions](/guide/hyperscale/cells-and-regions).

See [payload encryption](/guide/security/encryption).

## Runbooks

Onboarding and offboarding are operator workflows, implemented as sagas in a platform tenant-admin service so every step is retried, audited and resumable.

### Onboard a tenant

1. Create the catalog entry with status `Suspended` and the chosen model, region and limits.
2. Provision: nothing for `Shared`; create the schema for `SchemaPerTenant`; create the database through your infrastructure pipeline for `DatabasePerTenant`. Create the tenant key if it gets one.
3. Run framework migrations: `dotnet sinew store migrate --tenant seller-42`.
4. For dedicated brokers, apply the topology: `dotnet sinew topology --format terraform`.
5. Set status `Active`. The catalog change is broadcast; the tenant can sign in.

### Move a tenant from shared to dedicated

No code changes and no deployment:

1. **Pause.** Set status `Moving`. Admission returns 503 with `Retry-After` for the tenant's requests, consumers return the tenant's messages to the broker with `RetryLater`, and the tenant's relay pauses after the rows it has claimed are sent.
2. **Copy.** Copy the tenant's business rows **and** its framework rows: inbox, idempotency receipts, saga state, scheduled messages, parked messages, unsent outbox rows and quarantine. Leaving dedupe records behind would let redelivered messages apply twice in the new database.
3. **Verify.** Compare row counts and checksums per table.
4. **Switch.** Update the catalog entry: model `DatabasePerTenant`, the new connection secret, region. The change is broadcast.
5. **Resume.** Set status `Active`. The relay starts on the new database; requests and messages flow.
6. **Clean up.** After a verification window, delete the tenant's rows from the shared database.

Plan the pause: for a large tenant, step 2 dominates. Test the move on a copy first, and do it outside the tenant's peak hours.

### Offboard a tenant

1. Set status `Offboarding`. New requests get 404; new messages for the tenant are quarantined.
2. Drain: wait until the tenant's outbox has no unsent rows and its consumers have no in-flight work.
3. Export the tenant's data to the agreed location.
4. Schedule deletion after the contractual retention period: drop the database or schema, or delete the tenant's rows (by `tenant_id`, partition key prefix or key prefix) in batches.
5. Destroy the tenant's key. Anything encrypted with it, including backups and claim-check blobs, becomes unreadable.
6. Remove the catalog entry, keeping an audit tombstone.

## Observability

- **Metrics** carry an `sinew.tenant` tag with a cardinality guard: the top N tenants by volume (`TopTenantsInMetrics`, default 20) by name, everything else as `other`. Ten thousand sellers do not become ten thousand time series.
- **Traces and logs** carry the full tenant ID as an attribute; they are sampled, so cardinality is not a concern there.
- **Per-tenant dashboards** start with: request rate and shed rate, quota rejections, oldest outbox age per tenant database, consumer backlog by tenant, quarantine count by tenant.

See [observability](/guide/observability).

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Tenant cannot be resolved on HTTP | 404 |
| Message with unknown or suspended tenant | Quarantined as `UnknownTenant`; replay after onboarding or reactivation |
| Message with a tenant outside the consumer's scope | Quarantined as `AccessDenied` |
| Catalog database unavailable | Cached entries keep working for `CatalogCacheDuration`; new tenants cannot resolve until it returns |
| One tenant database down | That tenant's requests fail and its relay backs off; other tenants are unaffected |
| Tenant over quota | 429 with `Retry-After` for that tenant only |
| Tenant in `Moving` | 503 with `Retry-After`; messages wait at the broker |
| RLS setting missing on a connection | Queries return no rows (fails closed) |

## Testing cross-tenant leakage

The test host runs several tenants at once. Write tests that try to cross the boundary.

```csharp
[Fact]
public async Task Same_idempotency_key_in_two_tenants_creates_two_orders()
{
    await using var host = await TestHost.StartAsync(s => s.AddOrdersModule(), tenants: ["seller-42", "seller-7"]);

    var a = await host.SendAsync(new PlaceOrder(cartA, shipTo), caller: TestCaller.Tenant("seller-42"), idempotencyKey: "k-1");
    var b = await host.SendAsync(new PlaceOrder(cartB, shipTo), caller: TestCaller.Tenant("seller-7"),  idempotencyKey: "k-1");

    a.OrderId.Should().NotBe(b.OrderId);
}

[Fact]
public async Task Message_for_a_tenant_outside_the_workload_scope_is_quarantined()
{
    await using var host = await TestHost.StartAsync(s => s.AddInventoryModule(), tenants: ["seller-42"]);

    await host.DeliverAsync(new OrderPlaced(orderId, customerId, lines, 59.90m), tenant: "seller-999");

    host.Quarantined().Should().ContainSingle(q => q.Reason == QuarantineReason.UnknownTenant);
    host.Published<StockReserved>().Should().BeEmpty();
}
```

For the store, derive from the conformance kit's tenant isolation tests. They write data as one tenant and try to read, update, dedupe against and replay it as another, through every store interface, against your real database and policies:

```csharp
public sealed class OrdersTenantIsolation(PostgreSqlFixture db)
    : TenantIsolationTests<PostgreSqlFixture>(db), IClassFixture<PostgreSqlFixture>;
```

Run them whenever you add a business table: a table without a policy is the most common leak.

## Related

- [Message stores](/guide/stores/)
- [Admission and fairness](/guide/hyperscale/admission)
- [Cells and regions](/guide/hyperscale/cells-and-regions)
- [Access policy and caller identity](/guide/security/access)
- [Payload encryption](/guide/security/encryption)
- [Multi-tenancy design](/design/multi-tenancy)
