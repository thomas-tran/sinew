# Database queues

The database-queue transports use PostgreSQL or SQL Server tables as the message queue. They are for T1 services that do not have a broker yet: a back-office app, a B2B portal, or the first version of the e-commerce platform running Orders and Inventory against one PostgreSQL server. They pass the same conformance kit as broker adapters, so you can move a route to Service Bus, RabbitMQ or Kafka later by changing configuration.

## Quick start

```bash
dotnet add package Sinew.Transport.PostgreSqlQueue
```

```json
{
  "ConnectionStrings": {
    "Orders": "Host=db;Database=orders;Username=orders-app",
    "Queue":  "Host=db;Database=messaging;Username=messaging-app"
  },
  "Sinew": {
    "ServiceName": "orders",
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" },
    "Transports": {
      "events": { "Provider": "PostgreSqlQueue", "ConnectionStringName": "Queue" }
    },
    "Routes": { "orders.*": "events", "inventory.*": "events" }
  }
}
```

```csharp
o.AddTransport("events", t => t.UsePostgreSqlQueue("Queue"));
// SQL Server: t.UseSqlServerQueue("Queue")
```

Orders and Inventory each keep their own store. The queue database is shared between them and plays the role of the broker.

## When to use it

| Good fit | Poor fit |
|---|---|
| T1 services, up to about 1,000 messages per second | T2 and above |
| Teams that do not want to run a broker yet | Many subscribers on high-volume events |
| On-premises sites with only a database server | Cross-region fan-out |

## How it works

The relay copies committed outbox rows into the queue tables. Consumers claim rows in batches:

- **PostgreSQL**: `SELECT ... FOR UPDATE SKIP LOCKED`, woken by `LISTEN/NOTIFY` when new rows arrive, with polling as a backstop.
- **SQL Server**: `UPDLOCK, READPAST, ROWLOCK` hints and polling.

A claimed row carries a lease (owner and expiry). The consumer runs the handler and the dedupe record in its own store, then deletes the queue row. If the consumer crashes, the lease expires and another consumer claims the row.

```sql
-- Simplified PostgreSQL claim
WITH next AS (
    SELECT id FROM sinew_queue.messages
    WHERE destination = @destination AND due_at <= now() AND (lease_until IS NULL OR lease_until < now())
    ORDER BY id
    LIMIT @batch
    FOR UPDATE SKIP LOCKED)
UPDATE sinew_queue.messages m
SET lease_owner = @owner, lease_until = now() + @lease
FROM next WHERE m.id = next.id
RETURNING m.*;
```

For ordered destinations, the claim adds a condition that skips any row whose ordering key already has an older row pending or leased. `dotnet sinew store script` prints the full DDL and claim queries for review; `store migrate` applies them.

## Capabilities

| Capability | Value | Notes |
|---|---|---|
| Settlement | Row lease; delete on complete | `RetryLaterAsync` sets `due_at`; `RejectAsync` moves the row to quarantine |
| Ordering | Per key across consumers | The claim takes only the oldest unclaimed row per ordering key, so one key never runs on two consumers at once |
| Native dedupe | Yes | The queue table is keyed by message ID; a relay resend is an insert-if-absent |
| Native delay | Yes | `due_at` column; no maximum |
| Native dead letter | Quarantine table | Same operator tools as every transport |
| Lease renewal | Yes | The consumer extends `lease_until` while the handler runs |
| Max message | Database-bound | Adapter default 1 MiB; claim check above it keeps rows small |
| Broker-side filtering | Yes | Subscriptions store their patterns; fan-out happens on insert |

Native dedupe here is still an optimisation: the consumer's dedupe record in its own store stays the authority, because the queue row and the consumer's effects live in different databases.

## Options

| Key | Default | Meaning |
|---|---|---|
| `ConnectionStringName` | Required | Queue database |
| `Schema` | `sinew_queue` | Schema for queue tables |
| `PollingInterval` | `00:00:01` | Poll interval when no notification arrives; backs off to 5 s when idle |
| `ClaimBatchSize` | `50` | Rows claimed per query |
| `LeaseDuration` | `00:00:30` | Initial lease on a claimed row; renewed while the handler runs |
| `Retention` | `7.00:00:00` | How long completed-row tombstones are kept for dedupe of resends |
| Common keys | See [transports](/guide/transports/) | `AutoProvision` (creates the schema in Development), `MaxMessageBytes` |

## Topology mapping

| Logical element | Tables |
|---|---|
| Destination (queue or topic family) | Rows in `messages` with `destination = 'orders'` |
| Subscription | A row in `subscriptions` with the subscribing service and its `[Subscribe]` patterns; an event insert creates one queue row per matching subscription |
| Ordering key | `ordering_key` column, indexed with `destination` |
| Scheduled message | `due_at` in the future |
| Broadcast to all instances | Not supported; use a broker transport for broadcast |

## Sharing the store database

The queue may live in the same database as a service's store. This saves a server, but the queue's polling and claims then compete with business queries, and two services sharing one queue database couple their availability. For anything beyond development, give the queue its own database.

## Moving to a broker

Because feature code never sees the transport, moving off a database queue is:

1. Add the broker transport and change the route in configuration.
2. Deploy consumers, which drain the database queue and read the broker at the same time.
3. Deploy producers.
4. Remove the database-queue transport once its tables are empty.

Message IDs are preserved throughout, so a message that reaches the consumer through both paths is deduplicated.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Queue database unavailable | Relay backs off; outbox rows stay Ready in each service's store |
| Consumer crashes | Lease expires; another consumer claims the row |
| Lease renewal fails | Handler cancelled, transaction rolled back, row becomes claimable after expiry |
| Long-running claim transaction | Avoided: claims commit immediately and leases, not open transactions, protect the row |

## Testing

Feature tests use the in-memory transport. Integration tests can run the database-queue transport against a PostgreSQL or SQL Server container, which is also a convenient way to test multi-service flows without a broker.

## Limits

| Limit | Value |
|---|---|
| Scale tier | T1 (≤ 1k msg/s per service, a planning estimate) |
| Broadcast to all instances | Not supported |
| Message size | Adapter default 1 MiB; claim check above it |
| Wake-up | `LISTEN/NOTIFY` on PostgreSQL; polling on SQL Server |

## Related

- [Transports overview](/guide/transports/)
- [PostgreSQL store](/guide/stores/postgresql)
- [SQL Server store](/guide/stores/sql-server)
- [Durability](/guide/durability/)
- [Scale tiers](/guide/hyperscale/scale-tiers)
