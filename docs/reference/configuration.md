# Configuration reference

Every setting lives under one `Sinew` configuration section. You can set the same values in code through `AddSinew(o => ...)`; code wins over configuration, and explicit settings win over the defaults chosen by `ScaleTier`. Durations use the .NET `TimeSpan` format (`d.hh:mm:ss`). Environment variables use the standard double-underscore form, for example `Sinew__Relay__Mode=Cdc`.

Where a default depends on the scale tier, the cell says "tier" and the [scale tiers](/guide/hyperscale/scale-tiers#defaults-by-tier) page gives the values.

## Example

```json
{
  "Sinew": {
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" },
    "Transports": {
      "events":   { "Provider": "Kafka",           "ConnectionStringName": "Kafka" },
      "commands": { "Provider": "AzureServiceBus", "ConnectionStringName": "ServiceBus" }
    },
    "Routes": { "orders.*": "events", "inventory.*": "events", "payments.*": "commands" },
    "ScaleTier": "T2",
    "Relay": { "Mode": "Signal", "BatchSize": 100 },
    "Dedupe": { "Default": "Inbox", "RetentionDays": 7 },
    "Idempotency": { "DefaultWindow": "24:00:00" },
    "Admission": { "Enabled": true },
    "Telemetry": { "SampleRatio": 0.1, "Routes": { "Shop.Orders.PlaceOrder": { "SampleRatio": 1.0 } } },
    "Encryption": { "Provider": "AzureKeyVault", "KeyId": "orders-messages" }
  }
}
```

## Root

| Key | Type | Default | Description |
|---|---|---|---|
| `ScaleTier` | `T1`–`T4` | `T1` | Selects defaults for relay, dedupe, admission and sampling |
| `Routes:{pattern}` | string | none | Maps a `[Message]` name pattern (`orders.*`) to a transport name. First match by specificity wins |

## Store

| Key | Type | Default | Description |
|---|---|---|---|
| `Store:Provider` | enum | none | `SqlServer`, `PostgreSql`, `EntityFrameworkCore`, `CosmosDb`, `DynamoDb`, `MongoDb`, `Sqlite`, `InMemory`. Required for durable routes |
| `Store:ConnectionStringName` | string | none | Name in `ConnectionStrings` |
| `Store:Schema` | string | `sinew` | Schema (SQL), database (MongoDB) or container prefix (Cosmos DB) for framework tables |
| `Store:OutboxPartitionInterval` | TimeSpan | `1.00:00:00` | Time partition size for outbox cleanup by partition drop |
| `Store:OutboxRetention` | TimeSpan | `2.00:00:00` | Sent rows (signal mode) or partitions behind the CDC checkpoint older than this are removed |

Provider-specific settings are on each [store page](/guide/stores/).

## Transports

| Key | Type | Default | Description |
|---|---|---|---|
| `Transports:{name}:Provider` | enum | none | `AzureServiceBus`, `EventHubs`, `RabbitMq`, `Kafka`, `AmazonSqs`, `GooglePubSub`, `Mqtt`, `Dapr`, `PostgreSqlQueue`, `SqlServerQueue`, `InMemory`, `DurableLocal` |
| `Transports:{name}:ConnectionStringName` | string | none | Name in `ConnectionStrings` (not used by `InMemory`, `DurableLocal`) |
| `Transports:{name}:Provision` | bool | `true` in Development, otherwise `false` | Create topology at startup. Never enable in production |

Provider-specific keys (sessions, consumer groups, prefetch, share groups) are on each [transport page](/guide/transports/).

## Relay

| Key | Type | Default | Description |
|---|---|---|---|
| `Relay:Mode` | `Signal` \| `Cdc` | tier (`Signal` at T1–T2; `Cdc` at T3–T4 except SQL Server) | How committed rows reach the transport |
| `Relay:BatchSize` | int | `100` | Maximum messages per send batch |
| `Relay:Shards` | int | tier (1 at T1, 16 at T2+) | Outbox shards, each with one lease |
| `Relay:LeaseDuration` | TimeSpan | `00:00:30` | Shard or slot lease; another instance takes over after expiry |
| `Relay:SweepInterval` | TimeSpan | `00:00:10` | Signal mode: how often the sweeper looks for unsent rows |
| `Relay:MaxBackoff` | TimeSpan | `00:01:00` | Upper bound for backoff while the transport is unavailable |
| `Relay:Cdc:SlotName` | string | `sinew_<service>` | PostgreSQL replication slot |
| `Relay:Cdc:Publication` | string | `sinew_outbox` | PostgreSQL publication |
| `Relay:Cdc:PollDelay` | TimeSpan | `00:00:00.250` | Idle poll delay for Cosmos DB change feed, SQL Server change tables and DynamoDB Streams |
| `Relay:Cdc:CheckpointInterval` | TimeSpan | `00:00:01` | Maximum time between checkpoints while sending |

## Consumers and ordering

| Key | Type | Default | Description |
|---|---|---|---|
| `Consumers:MaxConcurrency` | int | `2 × ProcessorCount` | In-flight messages per listener |
| `Consumers:DrainTimeout` | TimeSpan | `00:00:30` | Time to finish in-flight work on shutdown or rebalance |
| `Consumers:KeyParallel` | bool | tier (`true` at T3+) | Process different keys inside one partition concurrently |
| `Consumers:TenantFairness:Enabled` | bool | `true` when tenancy is configured | Weighted fair queueing across tenants |
| `Consumers:TenantFairness:MaxConcurrencyPerTenant` | int or % | `25%` | Cap on one tenant's share of a listener |
| `Ordering:MaxActiveKeys` | int | `10000` | Keyed lanes held in memory per listener; idle lanes are evicted |
| `Ordering:MaxWaitingPerKey` | int | `100` | Messages buffered behind a parked key before overflow |
| `Ordering:OnOverflow` | `Pause` \| `Park` | `Pause` | Pause the shard or partition, or move waiting messages to the store's parked table |
| `Ordering:OnPoison` | `ParkKey` \| `SkipAndContinue` | `ParkKey` | Default poison policy for ordered routes |

## Dedupe and idempotency

| Key | Type | Default | Description |
|---|---|---|---|
| `Dedupe:Default` | `Inbox` \| `OffsetCheckpoint` \| `HandlerIsIdempotent` | tier (`Inbox`; `OffsetCheckpoint` on ordered-log consumer-group routes at T3+) | Default consumer dedupe strategy |
| `Dedupe:RetentionDays` | int | `7` | How long dedupe records are kept. Must cover the broker's redelivery and replay horizon |
| `Idempotency:DefaultWindow` | TimeSpan | `24:00:00` | Receipt lifetime for `[Idempotent]` routes |
| `Idempotency:RequireKey` | bool | `false` | Reject `[Idempotent]` HTTP requests without a key (400). When `false`, they run without a receipt |
| `Idempotency:HeaderName` | string | `Idempotency-Key` | Request header carrying the client key |
| `Idempotency:ConcurrentWait` | TimeSpan | `00:00:10` | How long a concurrent duplicate waits for the first result before 409 |

## Quarantine, sagas, scheduling and claim check

| Key | Type | Default | Description |
|---|---|---|---|
| `Quarantine:RetentionDays` | int | `30` | How long quarantined messages are kept |
| `Quarantine:ReplayRatePerSecond` | int | `50` | Default rate for bulk replay |
| `Sagas:TombstoneRetention` | TimeSpan | `7.00:00:00` | How long completed saga state is kept to absorb late messages |
| `Scheduling:PollInterval` | TimeSpan | `00:00:01` | How often due scheduled messages are picked up |
| `Scheduling:LeaseDuration` | TimeSpan | `00:00:30` | Lease for recurring-message evaluation |
| `ClaimCheck:Enabled` | bool | `true` | Use claim check for payloads above the threshold |
| `ClaimCheck:ThresholdBytes` | int | transport `MaxMessageBytes` minus 16 KB | Payload size that triggers claim check |
| `ClaimCheck:Provider` | `AzureBlob` \| `S3` \| `GoogleCloudStorage` | none | Blob store for claim-check bodies |
| `ClaimCheck:ConnectionStringName` | string | none | Blob store connection |
| `ClaimCheck:Container` | string | `sinew-claims` | Container or bucket |
| `ClaimCheck:Retention` | TimeSpan | `14.00:00:00` | Blob lifetime; must exceed dedupe retention plus quarantine replay needs |

## Access and manifest

| Key | Type | Default | Description |
|---|---|---|---|
| `Access:DecisionCacheTtl` | TimeSpan | `00:00:10` | Reuse of allow and deny decisions per caller and route (and tenant, for consumers) |
| `Manifest:Enforce` | bool | `true` | Refuse to start when runtime bindings differ from the embedded manifest |

## Admission

| Key | Type | Default | Description |
|---|---|---|---|
| `Admission:Enabled` | bool | `true` | Deadlines, shedding and rate limits |
| `Admission:AdaptiveConcurrency:Enabled` | bool | tier (`false` at T1–T2) | Per-route adaptive limits |
| `Admission:AdaptiveConcurrency:InitialLimit` | int | `20` | Starting limit per route |
| `Admission:AdaptiveConcurrency:MinLimit` | int | `4` | Lower bound |
| `Admission:AdaptiveConcurrency:MaxLimit` | int | `1000` | Upper bound |
| `Admission:AdaptiveConcurrency:Tolerance` | double | `1.5` | Latency ratio above baseline treated as queueing |
| `Admission:AdaptiveConcurrency:Window` | TimeSpan | `00:00:01` | Short measurement window |
| `Admission:Shedding:Enabled` | bool | `true` | Priority shedding under overload |
| `Admission:Shedding:CooldownSeconds` | int | `5` | Healthy time before the shed level steps down |
| `Admission:RetryAfter` | TimeSpan | `00:00:02` | Base `Retry-After` for shed requests (jittered up to 2×) |

## Encryption

The built Key Vault provider is registered in code with `UseKeyVaultKeyProvider` and reads `CurrentKeyId` and `Keys:{id}` from the section you pass it; see the [Key Vault key provider](/guide/security/key-vault). The keys below are the earlier design and are not read by any code.

| Key | Type | Default | Description |
|---|---|---|---|
| `Encryption:Provider` | `None` \| `AzureKeyVault` \| `AwsKms` \| `GoogleCloudKms` \| `Custom` | `None` | Key provider for `[Encrypted]` and claim check |
| `Encryption:KeyId` | string | none | KEK name, ARN or resource name |
| `Encryption:VaultUri` | URI | none | Azure Key Vault only |
| `Encryption:PerTenantKeys` | bool | `false` | Use per-tenant keys from the tenant catalog |
| `Encryption:DataKeyCacheTtl` | TimeSpan | `00:05:00` | DEK reuse period |
| `Encryption:DataKeyMaxMessages` | int | `10000` | DEK reuse limit |
| `Encryption:UnwrapCacheSize` | int | `1000` | Unwrapped DEKs cached by consumers |

## Tenancy and cells

| Key | Type | Default | Description |
|---|---|---|---|
| `Tenancy:Default:Model` | `Shared` \| `SchemaPerTenant` \| `DatabasePerTenant` | `Shared` | Model for tenants without a catalog override |
| `Tenancy:Default:Isolation` | `RowLevelSecurity` \| `None` | `RowLevelSecurity` | Shared-model enforcement on SQL stores |
| `Cells:Cell` | string | none | This deployment's cell ID; cells are off when empty |
| `Cells:Region` | string | none | Written to the `originregion` envelope extension |
| `Cells:MisroutedStatus` | int | `421` | HTTP status for requests owned by another cell |
| `Cells:HomeRegionSource` | `Catalog` \| `Router` | `Catalog` | Source of each ordering key's home region |

Tenant resolution and catalogs are configured in code; see [multi-tenancy](/guide/multi-tenancy).

## Telemetry, health and diagnostics

| Key | Type | Default | Description |
|---|---|---|---|
| `Telemetry:SampleRatio` | double | tier (1.0, 1.0, 0.1, 0.01) | Default trace sampling ratio per route |
| `Telemetry:Routes:{route}:SampleRatio` | double | inherits | Per-route override |
| `Telemetry:AlwaysSampleFailures` | bool | `true` | Start a trace for failed dispatches even when not sampled |
| `Telemetry:TenantTag` | `Off` \| `TopN` | `Off` | Tag metrics with the tenant through the cardinality guard |
| `Telemetry:TenantTagLimit` | int | `50` | Top N tenants tagged; the rest report as `other` |
| `Audit:QueueCapacity` | int | `10000` | Buffered audit records before records are dropped and counted |
| `Health:OutboxAgeDegraded` | TimeSpan | `00:01:00` | Oldest outbox age that marks the relay check degraded |
| `Diagnostics:StartupReport` | `Log` \| `File` \| `None` | `Log` | Where the startup report goes |
| `Diagnostics:FailOnWarnings` | bool | `false` | Treat startup warnings as errors |

## AI

| Key | Type | Default | Description |
|---|---|---|---|
| `AI:Mcp:Path` | string | `/mcp` | MCP endpoint path for `MapMcpTools` |
| `AI:Mcp:Resource` | URI | none | Resource identifier; tokens must carry it as audience |
| `AI:Mcp:AuthenticationScheme` | string | default scheme | Authentication scheme that validates MCP tokens |
| `AI:Mcp:AuthorizationServers` | URI[] | none | Published in protected resource metadata |
| `AI:ModelRateLimit:MaxWait` | TimeSpan | `00:00:10` | Longest wait for a provider `Retry-After` |
| `AI:TokenBudget:MaxTokensPerRequest` | int | `4000` | Per-request token cap for `[TokenBudget]` routes |
| `AI:TokenBudget:ReconcileInterval` | TimeSpan | `00:00:10` | Budget reconciliation through the store |
| `AI:Budgets:{name}:PerUser` / `PerTenant` | long | none | Token budget per window |
| `AI:Budgets:{name}:Window` | TimeSpan | `1.00:00:00` | Budget window |

## Hosting

| Key | Type | Default | Description |
|---|---|---|---|
| `Hosting:Serverless:FlushTimeout` | TimeSpan | `00:00:10` | Inline outbox flush budget per invocation |

## Related

- [Configuration guide](/guide/configuration)
- [Scale tiers](/guide/hyperscale/scale-tiers)
- [Metrics reference](/reference/metrics)
- [Package reference](/reference/packages)
