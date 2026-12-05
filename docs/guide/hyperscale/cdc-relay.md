# CDC relay

The CDC relay moves committed outbox rows to the transport by reading the database's change log instead of claiming rows with updates. Only the insert touches the hot database: no claim, no mark-sent, no delete scans. Use it from T3 (20k msg/s per service and up), or earlier when relay writes show up as contention on the order database.

## Quick start

PostgreSQL, Orders service:

```sql
-- once, by a DBA (logical replication must be enabled: wal_level = logical)
ALTER SYSTEM SET max_slot_wal_keep_size = '50GB';   -- cap WAL kept for a stalled slot
SELECT pg_reload_conf();
```

```bash
dotnet sinew store migrate --provider PostgreSql --connection "$ORDERS_DB" --relay cdc
```

```json
{
  "Sinew": {
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" },
    "ScaleTier": "T3",
    "Relay": { "Mode": "Cdc" }
  }
}
```

`store migrate --relay cdc` creates the publication on the outbox table and the replication slot. At startup the relay takes a lease on the slot, so exactly one instance streams from it at a time.

## How it works

1. The unit of work inserts outbox rows in the business transaction, exactly as in signal mode.
2. The relay reads committed inserts from the change log in commit order.
3. It groups them into batches per destination and ordering-key shard and sends them.
4. After the broker acknowledges a batch, the relay stores its log position (the checkpoint). On PostgreSQL this is the slot's confirmed flush position; on other stores it is a checkpoint row or lease document.
5. Old outbox data is removed by dropping whole time partitions once the checkpoint has passed them.

After a crash or failover, the next relay resumes from the last checkpoint and resends anything sent but not yet checkpointed, with the same message IDs. Consumers drop those duplicates. Nothing committed is lost, and nothing is applied twice. The [relay design page](/design/relay) covers leases and fencing.

See the [flash-sale order path](/diagrams/05-high-throughput-dataflow.html) for where the relay sits at T3.

## Store support and latency

Latency differs a lot by store. These are the characteristics of each database's change capture, not Sinew measurements.

| Store | Change source | Typical delay to the relay | Notes |
|---|---|---|---|
| PostgreSQL | Logical decoding (`pgoutput`) through a replication slot | Typically sub-second | Meets the ≤ 1 s p99 target at T3. One slot per database |
| Cosmos DB | Change feed | Near real-time, but the change feed processor waits 5 s by default when idle | Set `Relay:Cdc:PollDelay` (default here: 250 ms). Lower values cost more request units |
| SQL Server | SQL Server CDC (capture job reads the transaction log into change tables) | Polls every 5 s by default; 5–20 s end to end | The capture job interval is a database setting (`sys.sp_cdc_change_job`) |
| Azure SQL Database | SQL Server CDC with a managed scheduler | Capture runs on a fixed 20 s schedule, with no SLA | Not suitable for sub-second delivery |
| DynamoDB | DynamoDB Streams | Usually around a second; not covered by the latency target | Stream records are kept for 24 hours, which bounds how long the relay can be down |
| MongoDB, SQLite | — | — | Signal mode only |

Because of these numbers, SQL Server services that need sub-second delivery at T3 stay on partitioned signal relays; the T3 tier default does not switch SQL Server to CDC unless you set `Relay:Mode` explicitly.

## Configuration

| Key | Default | Meaning |
|---|---|---|
| `Relay:Mode` | `Signal` at T1–T2, `Cdc` at T3–T4 (except SQL Server) | `Signal` or `Cdc` |
| `Relay:BatchSize` | `100` | Maximum messages per send batch |
| `Relay:Cdc:SlotName` | `sinew_<service>` | PostgreSQL replication slot |
| `Relay:Cdc:Publication` | `sinew_outbox` | PostgreSQL publication |
| `Relay:Cdc:PollDelay` | `00:00:00.250` | Idle poll delay for Cosmos DB change feed, SQL Server change tables and DynamoDB Streams |
| `Relay:Cdc:CheckpointInterval` | `00:00:01` | Maximum time between checkpoints while sending |
| `Relay:LeaseDuration` | `00:00:30` | Relay lease on the slot or feed; another instance takes over after it expires |
| `Store:OutboxPartitionInterval` | `1.00:00:00` | Time partition size for drop-based cleanup |
| `Store:OutboxRetention` | `2.00:00:00` | Partitions older than this and behind the checkpoint are dropped |

The CDC implementation is an open decision in the architecture: an embedded logical-decoding reader or Debezium. The configuration above describes the embedded reader; with Debezium, the relay reads Debezium's topic instead of the database and the checkpoint is Debezium's offset.

## Ordering

The change log delivers commits in commit order per database. The relay keeps that order per ordering key when it batches: rows for `OrderId` 42 are always sent in commit order to the same partition, shard or session. Rows with different keys may be sent in parallel. Across databases (sharded Orders), there is no global order and none is needed, because each key lives in exactly one shard.

## Operating it

### Replication slot retention (PostgreSQL)

A replication slot keeps WAL until the relay confirms it. If the relay stops, WAL accumulates and can fill the disk. Protect the database:

- Set `max_slot_wal_keep_size` so a stalled slot is invalidated instead of filling the disk.
- Alert on `sinew.cdc.retained` (bytes of WAL held by the slot) well below that cap.
- If a slot is invalidated, the relay cannot resume from it. Run `dotnet sinew store migrate --relay cdc --recreate-slot`; the relay then sweeps outbox rows newer than its last checkpoint from the table and resends them. Consumers deduplicate the overlap.

### Database per tenant

CDC needs one change stream per database (one PostgreSQL slot each). With many tenant databases, the slot count and the connections to hold them open become the limit. Database-per-tenant deployments with large tenant counts use signal mode; a few large dedicated tenants can use CDC.

### Switching from signal mode

1. Enable change capture and create the slot (`store migrate --relay cdc`).
2. Deploy with `Relay:Mode: Cdc`.
3. On first start, the CDC relay records the current log position, drains rows still marked Ready by signal mode, then tails the log from the recorded position.

Rows can be sent twice around the switch; consumers deduplicate them. Switching back to signal mode works the same way in reverse.

## Failure behaviour

| Failure | Detection | Recovery | Guarantee kept |
|---|---|---|---|
| Relay crashes after send, before checkpoint | Lease expires | Next owner resumes from checkpoint and resends | Same message IDs; consumers deduplicate |
| Broker unavailable | Send errors | Relay backs off; the log position does not advance | Rows stay in the log; nothing lost |
| Stale relay keeps running after losing its lease | Fencing token check on checkpoint | Its checkpoint write is rejected and it stops | One active relay per slot |
| Slot invalidated (WAL cap hit) | Relay start error | Recreate slot; sweep from last checkpoint | Nothing lost; duplicates deduplicated |
| DynamoDB relay down longer than 24 h | Stream records expired | Sweep the outbox table from the last checkpoint | Nothing lost while outbox items are retained |
| Cosmos DB lease container unavailable | Change feed processor errors | Retries with backoff | Delivery delayed |

Watch `sinew.cdc.lag` (seconds between commit and relay read) and `sinew.outbox.oldest_age`. A growing lag with a healthy broker means the relay cannot keep up: add outbox shards on more databases, since one slot is read by one relay.

## Testing

Relay semantics are covered by the store conformance kit (kill relay after send, expire leases, duplicate checks) and the deterministic simulator for lease, fence and checkpoint logic. For your own service, functional tests do not need CDC: the in-memory store delivers immediately. Validate CDC latency against your real database in a staging environment, because capture intervals are database settings.

## Related

- [Durability: outbox and relay modes](/guide/durability/)
- [Scale tiers](/guide/hyperscale/scale-tiers)
- [PostgreSQL store](/guide/stores/postgresql)
- [SQL Server store](/guide/stores/sql-server)
- [Cosmos DB store](/guide/stores/cosmos-db)
- [Relay design](/design/relay)
