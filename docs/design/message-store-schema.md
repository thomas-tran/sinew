# Message store schema design

The message store holds everything the framework must commit atomically with business data: outbox rows, consumer dedupe records, idempotency receipts, saga state, scheduled and parked messages, quarantine, leases and the tenant catalog. This page gives the DDL for PostgreSQL and SQL Server, the exact claim and merge statements, retention by partition, the document and item designs for Cosmos DB and DynamoDB, and the migration strategy. Choosing a store is covered in [stores](/guide/stores/).

## Responsibilities

- Provide tables whose writes can join the business transaction (relational), transactional batch (Cosmos DB) or `TransactWriteItems` (DynamoDB).
- Keep claim, dedupe and merge operations to one statement or one round trip each.
- Clean up by dropping or truncating partitions, not by large `DELETE` scans, wherever the store supports it.
- Lead every key with the tenant in shared-tenancy databases.
- Evolve without downtime ([versioning and compatibility](/design/versioning-and-compatibility)).

## Non-goals

- Business tables, row-level security policies on them, and the tenant resolver: see [multi-tenancy](/design/multi-tenancy).
- Event sourcing streams.
- Cross-database transactions. One unit of work commits in one database or one store partition.

## Context

The store sits under the dispatcher's unit of work, the [relay](/design/relay), the [consumer host](/design/consumer-host), [sagas](/design/sagas) and [scheduling](/design/scheduling). Those pages use logical column names; this page is the physical definition. The relay's `status` values `ready`, `sent` and `quarantined` are stored as `0`, `1` and `2`.

Conventions for both relational stores:
- All framework objects live in schema `sinew` (`Store:Schema`, configurable).
- `tenant_id` is `NOT NULL` with `''` for services without tenancy, so it can lead every key.
- Times are UTC. Database clocks, not application clocks, decide lease expiry and due times.
- Message IDs: PostgreSQL `uuid` (bytewise order matches UUIDv7 time order). SQL Server `binary(16)` in RFC 9562 big-endian order, because `uniqueidentifier` sorts by its last six bytes and would scatter UUIDv7 inserts ([envelope and codecs](/design/envelope-and-codecs)).

## Data structures: PostgreSQL

Supported versions: PostgreSQL 14 and later (`int8multirange`, `DETACH PARTITION CONCURRENTLY`). Logical-replication slot failover for CDC needs 17 ([relay](/design/relay)).

### Outbox

```sql
CREATE SCHEMA IF NOT EXISTS sinew;

-- CACHE 1 is required: PostgreSQL caches sequence values per session, so a larger cache
-- would let a later transaction get a lower seq than an earlier one for the same key.
CREATE SEQUENCE IF NOT EXISTS sinew.outbox_seq AS bigint CACHE 1;

CREATE TABLE IF NOT EXISTS sinew.outbox (
    created_bucket   integer     NOT NULL,              -- days since 1970-01-01 (Store:Outbox:PartitionInterval)
    shard            smallint    NOT NULL,              -- xxHash64(tenant + key) mod shard count, fixed at staging
    shard_epoch      smallint    NOT NULL DEFAULT 0,
    seq              bigint      NOT NULL DEFAULT nextval('sinew.outbox_seq'),
    message_id       uuid        NOT NULL,
    tenant_id        text        NOT NULL DEFAULT '',
    message_type     text        NOT NULL,              -- wire name
    contract_version smallint    NOT NULL,
    destination      text        NOT NULL,              -- logical transport destination
    topic            text        NULL,                  -- resolved at staging
    ordering_key     text        NULL,
    envelope         bytea       NOT NULL,              -- compact-encoded header
    payload          bytea       NOT NULL,              -- stored bytes, or empty when claim-checked
    payload_hash     bytea       NOT NULL,              -- XxHash128, 16 bytes
    trace_parent     text        NULL,
    created_at       timestamptz NOT NULL DEFAULT now(),
    due_at           timestamptz NOT NULL DEFAULT now(),
    deliver_at       timestamptz NULL,                  -- final-hop native scheduling
    status           smallint    NOT NULL DEFAULT 0,    -- 0 ready, 1 sent, 2 quarantined
    claim_owner      text        NULL,
    claim_fence      bigint      NULL,
    claim_until      timestamptz NULL,
    attempts         integer     NOT NULL DEFAULT 0,
    last_error       text        NULL,
    sent_at          timestamptz NULL,
    PRIMARY KEY (created_bucket, shard, seq)
) PARTITION BY RANGE (created_bucket);

-- Created per partition by the partition maintainer, for example:
CREATE TABLE IF NOT EXISTS sinew.outbox_d20427 PARTITION OF sinew.outbox FOR VALUES FROM (20427) TO (20428);

CREATE INDEX IF NOT EXISTS ix_outbox_ready   ON sinew.outbox (shard, seq) INCLUDE (claim_fence, claim_until) WHERE status = 0;
CREATE INDEX IF NOT EXISTS ix_outbox_message ON sinew.outbox (message_id);
```

- There is **no default partition**. The maintainer creates partitions `Store:Outbox:PartitionsAhead` intervals ahead (3 days by default). A missing partition fails the insert, and therefore the business transaction, loudly; the `sinew.store.partitions_ahead` gauge alerts long before that. Without a default partition, old partitions can be detached concurrently.
- In CDC mode `ix_outbox_ready` is not created: rows are never claimed or updated.
- Rows quarantined by the relay (for example `Oversize`) are copied to `sinew.quarantine` when marked, so a partition is droppable once no row in it is `ready`.

### Claim and mark (signal mode)

```sql
-- CLAIM: one shard, in seq order, adopting rows from older fences
WITH next AS (
    SELECT created_bucket, shard, seq
    FROM sinew.outbox
    WHERE shard = @shard AND status = 0 AND due_at <= now()
      AND (claim_fence IS NULL OR claim_fence < @fence OR claim_until < now())
    ORDER BY seq
    LIMIT @batch
    FOR UPDATE SKIP LOCKED)
UPDATE sinew.outbox o
SET claim_owner = @owner, claim_fence = @fence, claim_until = now() + @claim_ttl
FROM next
WHERE o.created_bucket = next.created_bucket AND o.shard = next.shard AND o.seq = next.seq
RETURNING o.message_id, o.seq, o.destination, o.topic, o.ordering_key, o.envelope, o.payload, o.trace_parent;

-- MARK_SENT: fenced; fewer rows than ids means the lease was lost
UPDATE sinew.outbox SET status = 1, sent_at = now()
WHERE message_id = ANY(@ids) AND claim_fence = @fence;

-- RELEASE: not accepted by the broker
UPDATE sinew.outbox SET claim_until = now(), attempts = attempts + 1, last_error = @error
WHERE message_id = ANY(@ids) AND claim_fence = @fence;
```

Invariant: `seq` order is the commit order of the producing transactions, for every row of the outbox, whether or not the producers serialize writes per key. The relay claims only committed rows, so a row is claimable only after every row with a lower `seq` is visible. A shard has one lease holder, which claims in `seq` order.

On PostgreSQL the built store (ADR [M2](/adr/M2-outbox-ordering)) enforces this with `seq` set at commit instead of at insert: `seq` is a nullable unique `bigint` fed from `outbox_sequence` (`CACHE 1`), and a deferred `CONSTRAINT TRIGGER ... AFTER INSERT` takes `pg_advisory_xact_lock` and draws the values, so the next stager draws only after the previous one is visible. One lock covers the whole outbox, because per-shard locks taken in different orders deadlock at commit. Cost: staging transactions commit one at a time. The `GENERATED ALWAYS AS IDENTITY` column in the DDL below is the earlier design; the built schema differs as described here.

### Inbox and business keys

The inbox is partitioned into a fixed **ring** of daily slots. The slot is derived from the timestamp embedded in the UUIDv7 message ID, so every redelivery of a message lands in the same slot and the primary key enforces uniqueness. Cleanup truncates the slot about to be reused; there is no partition DDL at runtime.

```sql
-- Slots = Dedupe:RetentionDays + 3 (default 10): retention, today, one day of clock skew ahead, one free slot
CREATE TABLE IF NOT EXISTS sinew.inbox (
    slot          smallint    NOT NULL,                 -- (uuidv7_unix_ms / 86400000) mod slots
    tenant_id     text        NOT NULL DEFAULT '',
    consumer      text        NOT NULL,
    message_id    uuid        NOT NULL,
    payload_hash  bytea       NOT NULL,
    processed_at  timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (slot, tenant_id, consumer, message_id)
) PARTITION BY LIST (slot);

CREATE TABLE IF NOT EXISTS sinew.inbox_s0 PARTITION OF sinew.inbox FOR VALUES IN (0);
-- ... one partition per slot, created by the migration

-- Business-key dedupe ([Dedupe(Key = ...)]) and non-UUIDv7 foreign IDs
CREATE TABLE IF NOT EXISTS sinew.inbox_key (
    tenant_id     text        NOT NULL DEFAULT '',
    consumer      text        NOT NULL,
    dedupe_key    text        NOT NULL,
    payload_hash  bytea       NOT NULL,
    processed_at  timestamptz NOT NULL DEFAULT now(),
    expires_at    timestamptz NOT NULL,
    PRIMARY KEY (tenant_id, consumer, dedupe_key)
);
CREATE INDEX IF NOT EXISTS ix_inbox_key_expiry ON sinew.inbox_key (expires_at);
```

```sql
-- Dedupe insert, first statement of the handler transaction
INSERT INTO sinew.inbox (slot, tenant_id, consumer, message_id, payload_hash)
VALUES (@slot, @tenant, @consumer, @id, @hash)
ON CONFLICT DO NOTHING;
-- 0 rows: duplicate. Read the stored hash to tell a duplicate from an IdConflict:
SELECT payload_hash FROM sinew.inbox
WHERE slot = @slot AND tenant_id = @tenant AND consumer = @consumer AND message_id = @id;

-- Daily cleanup of the slot that becomes "tomorrow + 1"
SET LOCAL lock_timeout = '2s';
TRUNCATE sinew.inbox_s7;
```

- A concurrent duplicate blocks on the primary key until the first transaction ends, then sees the conflict.
- A message whose ID timestamp is skewed far from the receive time gets a shorter or longer effective retention. The consumer reports `sinew.consumer.clock_skew` when the difference exceeds 5 minutes.
- Batch consumers insert with a multi-row `INSERT ... ON CONFLICT DO NOTHING RETURNING message_id`, or binary `COPY` into a temporary table followed by one insert-select.

### Offset checkpoints

```sql
CREATE TABLE IF NOT EXISTS sinew.offset_checkpoint (
    consumer      text           NOT NULL,              -- consumer group
    topic         text           NOT NULL,
    partition_id  integer        NOT NULL,
    stripe        smallint       NOT NULL DEFAULT 0,    -- Consumer:CheckpointStripes
    generation    bigint         NOT NULL DEFAULT 0,    -- group generation or shard fencing token
    watermark     bigint         NOT NULL DEFAULT 0,    -- lowest offset not yet completed
    completed     int8multirange NOT NULL DEFAULT '{}', -- completed offsets above the watermark
    updated_at    timestamptz    NOT NULL DEFAULT now(),
    PRIMARY KEY (consumer, topic, partition_id, stripe)
);
```

```sql
-- Monotone merge, inside the handler transaction (last statement before commit)
UPDATE sinew.offset_checkpoint
SET watermark  = GREATEST(watermark, @proposed_w),
    completed  = (completed + int8multirange(int8range(@offset, @offset + 1)))
                 - int8multirange(int8range(NULL, GREATEST(watermark, @proposed_w))),
    updated_at = now()
WHERE consumer = @consumer AND topic = @topic AND partition_id = @partition
  AND stripe = @stripe AND generation = @generation;
-- 0 rows: fenced out by a newer owner; the transaction rolls back with its effects

-- On assignment: take ownership, waiting for the old owner's in-flight transactions
INSERT INTO sinew.offset_checkpoint (consumer, topic, partition_id, stripe)
VALUES (@consumer, @topic, @partition, @stripe) ON CONFLICT DO NOTHING;
UPDATE sinew.offset_checkpoint SET generation = @generation
WHERE consumer = @consumer AND topic = @topic AND partition_id = @partition AND generation < @generation;
```

`int8multirange` keeps the completed set as merged ranges, so the merge is one statement and the row stays small (usually under 100 bytes). Batch transactions pass all their offsets as one multirange. The merge algorithm and stripe semantics are in [consumer host](/design/consumer-host).

### Idempotency receipts

Partitioned by expiry day. A unique index cannot span partitions, so one execution per key is enforced by a transaction-scoped advisory lock on the key hash, taken before the probe ([dispatcher and pipeline](/design/dispatcher-and-pipeline)).

```sql
CREATE TABLE IF NOT EXISTS sinew.idempotency_receipt (
    expires_bucket integer     NOT NULL,                -- days since epoch of expires_at
    tenant_id      text        NOT NULL DEFAULT '',
    caller_id      text        NOT NULL,                -- UserId, ServiceId, or agent:{id}:{actingFor}
    route_id       text        NOT NULL,
    client_key     text        NOT NULL,                -- Idempotency-Key, at most 255 characters
    request_hash   bytea       NOT NULL,                -- SHA-256 of the canonical command
    status_code    smallint    NOT NULL,
    content_type   text        NULL,
    result         bytea       NULL,                    -- NULL when larger than MaxStoredResultBytes
    created_at     timestamptz NOT NULL DEFAULT now(),
    expires_at     timestamptz NOT NULL,
    PRIMARY KEY (expires_bucket, tenant_id, caller_id, route_id, client_key)
) PARTITION BY RANGE (expires_bucket);
```

Partitions are created `Idempotency:MaxWindow` plus 2 days ahead; a partition is dropped when its day has passed. The probe filters `expires_bucket >= today AND expires_at > now()`, which prunes to at most `MaxWindow / 1 day + 1` partitions.

### Saga state

```sql
CREATE TABLE IF NOT EXISTS sinew.saga_state (
    tenant_id      text        NOT NULL DEFAULT '',
    saga_type      text        NOT NULL,
    correlation_id text        NOT NULL,
    saga_id        uuid        NOT NULL,
    version        integer     NOT NULL,
    status         smallint    NOT NULL DEFAULT 0,      -- 0 active, 1 completed (tombstone)
    state          jsonb       NOT NULL,                -- serialized TState, including Stage
    processed_ids  bytea       NOT NULL DEFAULT '\x',   -- last N message IDs (16 bytes each), ring
    timeout_id     uuid        NULL,                    -- scheduled timeout message
    created_at     timestamptz NOT NULL DEFAULT now(),
    updated_at     timestamptz NOT NULL DEFAULT now(),
    expires_at     timestamptz NULL,                    -- completed_at + [Saga(Retention)], default 7 days
    PRIMARY KEY (tenant_id, saga_type, correlation_id)
);
CREATE INDEX IF NOT EXISTS ix_saga_expiry ON sinew.saga_state (expires_at) WHERE status = 1;
```

Updates are `UPDATE ... SET version = @v + 1, ... WHERE tenant_id = @t AND saga_type = @s AND correlation_id = @c AND version = @v`; zero rows means another listener won, and the message is retried against the new state.

### Scheduled and parked messages

```sql
CREATE TABLE IF NOT EXISTS sinew.scheduled_message (
    tenant_id        text        NOT NULL DEFAULT '',
    scheduled_id     uuid        NOT NULL,              -- the message ID it will be sent with
    due_at           timestamptz NOT NULL,
    kind             smallint    NOT NULL,              -- 0 one-off, 1 retry, 2 saga timeout, 3 recurring
    shard            smallint    NOT NULL,
    shard_epoch      smallint    NOT NULL DEFAULT 0,
    message_type     text        NOT NULL,
    contract_version smallint    NOT NULL,
    destination      text        NOT NULL,
    topic            text        NULL,
    ordering_key     text        NULL,
    envelope         bytea       NOT NULL,
    payload          bytea       NOT NULL,
    payload_hash     bytea       NOT NULL,
    created_at       timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, scheduled_id)
) WITH (fillfactor = 90);
CREATE INDEX IF NOT EXISTS ix_scheduled_due ON sinew.scheduled_message (due_at);

-- Promotion (scheduler lease holder): due rows move to the outbox in one transaction
WITH due AS (
    SELECT tenant_id, scheduled_id FROM sinew.scheduled_message
    WHERE due_at <= now() + @lookahead
    ORDER BY due_at LIMIT @batch
    FOR UPDATE SKIP LOCKED),
moved AS (
    DELETE FROM sinew.scheduled_message s USING due
    WHERE s.tenant_id = due.tenant_id AND s.scheduled_id = due.scheduled_id
    RETURNING s.*)
INSERT INTO sinew.outbox (created_bucket, shard, shard_epoch, message_id, tenant_id, message_type, contract_version,
                        destination, topic, ordering_key, envelope, payload, payload_hash, due_at)
SELECT @today_bucket, shard, shard_epoch, scheduled_id, tenant_id, message_type, contract_version,
       destination, topic, ordering_key, envelope, payload, payload_hash, due_at
FROM moved;

CREATE TABLE IF NOT EXISTS sinew.park_marker (
    tenant_id        text        NOT NULL DEFAULT '',
    consumer         text        NOT NULL,
    ordering_key     text        NOT NULL,
    source_partition integer     NOT NULL,              -- partition or shard, to load on assignment
    state            smallint    NOT NULL,              -- 0 parked, 1 blocked (poison, OnPoison.ParkKey)
    head_message_id  uuid        NOT NULL,
    reason           text        NULL,
    parked_at        timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, consumer, ordering_key)
);
CREATE INDEX IF NOT EXISTS ix_park_marker_partition ON sinew.park_marker (consumer, source_partition);

CREATE TABLE IF NOT EXISTS sinew.parked_message (
    tenant_id     text        NOT NULL DEFAULT '',
    consumer      text        NOT NULL,
    ordering_key  text        NOT NULL,
    seq           bigint      GENERATED ALWAYS AS IDENTITY,
    message_id    uuid        NOT NULL,
    envelope      bytea       NOT NULL,
    payload       bytea       NOT NULL,
    payload_hash  bytea       NOT NULL,
    parked_at     timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, consumer, ordering_key, seq)
);
```

In CDC mode delayed rows must not enter the outbox before they are due (the change stream would deliver them immediately), so every delay goes through `scheduled_message`. In signal mode, delays shorter than `Scheduling:OutboxHorizon` (15 minutes) may be written straight to the outbox with a future `due_at`. Cancellation deletes the scheduled row in the caller's transaction; late-cancel behaviour is defined in [scheduling](/design/scheduling).

### Quarantine

```sql
CREATE TABLE IF NOT EXISTS sinew.quarantine (
    tenant_id       text        NOT NULL DEFAULT '',
    quarantine_id   uuid        NOT NULL,               -- UUIDv7
    message_id      uuid        NOT NULL,
    source          smallint    NOT NULL,               -- 0 consumer, 1 relay, 2 scheduler
    route_id        text        NOT NULL,
    consumer        text        NULL,
    reason          text        NOT NULL,               -- RetriesExhausted, IdConflict, UnknownContract, InvalidEnvelope,
                                                        -- Expired, Oversize, DecodeFailed, DecryptFailed, ClaimCheckMissing,
                                                        -- ClaimCheckMismatch, Denied, TenantUnknown, TenantForbidden, NotFound, Invalid
    fingerprint     bytea       NULL,                   -- XxHash64(exception type + top frame)
    error_type      text        NULL,
    error_message   text        NULL,                   -- redacted
    envelope        bytea       NOT NULL,
    payload         bytea       NULL,                   -- NULL when claim-checked (reference in envelope)
    payload_hash    bytea       NOT NULL,
    attempts        integer     NOT NULL,
    first_failed_at timestamptz NOT NULL,
    quarantined_at  timestamptz NOT NULL DEFAULT now(),
    status          smallint    NOT NULL DEFAULT 0,     -- 0 open, 1 replayed, 2 discarded
    resolved_by     text        NULL,
    resolved_at     timestamptz NULL,
    resolution      text        NULL,                   -- operator reason
    expires_at      timestamptz NOT NULL,               -- Quarantine:RetentionDays (30) after resolution
    PRIMARY KEY (tenant_id, quarantine_id)
);
CREATE INDEX IF NOT EXISTS ix_quarantine_route  ON sinew.quarantine (tenant_id, route_id, reason, quarantined_at) WHERE status = 0;
CREATE INDEX IF NOT EXISTS ix_quarantine_fp     ON sinew.quarantine (fingerprint, quarantined_at) WHERE status = 0;
CREATE INDEX IF NOT EXISTS ix_quarantine_expiry ON sinew.quarantine (expires_at) WHERE status <> 0;
```

### Leases

```sql
CREATE TABLE IF NOT EXISTS sinew.lease (
    resource      text        PRIMARY KEY,              -- relay:{db}:{shard}, relay-cdc:{db}, member:{instance}, schedule:{name}
    owner         text        NOT NULL,
    fencing_token bigint      NOT NULL,
    acquired_at   timestamptz NOT NULL,
    expires_at    timestamptz NOT NULL
);

-- TryAcquire: a new acquisition always increments the token
INSERT INTO sinew.lease AS l (resource, owner, fencing_token, acquired_at, expires_at)
VALUES (@resource, @owner, 1, now(), now() + @ttl)
ON CONFLICT (resource) DO UPDATE
SET owner = EXCLUDED.owner, fencing_token = l.fencing_token + 1,
    acquired_at = now(), expires_at = EXCLUDED.expires_at
WHERE l.expires_at < now()
RETURNING resource, owner, fencing_token, expires_at;           -- no row: held by someone else

-- Renew: only the current, unexpired holder
UPDATE sinew.lease SET expires_at = now() + @ttl
WHERE resource = @resource AND owner = @owner AND fencing_token = @token AND expires_at > now()
RETURNING expires_at;

-- Release: expire, never delete, so the token keeps increasing
UPDATE sinew.lease SET expires_at = now()
WHERE resource = @resource AND owner = @owner AND fencing_token = @token;
```

Invariant: `fencing_token` is strictly increasing per resource. Rows are never deleted while the resource can be used.

### Tenant catalog and schema version

```sql
CREATE TABLE IF NOT EXISTS sinew.tenant (
    tenant_id        text        PRIMARY KEY,
    status           smallint    NOT NULL,              -- 0 active, 1 suspended, 2 moving, 3 offboarding
    model            smallint    NOT NULL,              -- 0 shared, 1 schema, 2 database, 3 cell
    isolation        smallint    NOT NULL,              -- 0 none, 1 row-level security
    schema_name      text        NULL,
    connection_name  text        NULL,                  -- name of a connection string or secret, never the secret
    region           text        NULL,
    cell             text        NULL,
    key_id           text        NULL,                  -- per-tenant data key
    weight           smallint    NOT NULL DEFAULT 1,    -- relay and consumer fair-share weight
    limits           jsonb       NOT NULL DEFAULT '{}', -- rate limits and quotas
    relay_paused     boolean     NOT NULL DEFAULT false,
    version          integer     NOT NULL DEFAULT 1,
    updated_at       timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS sinew.schema_version (
    component      text        NOT NULL,                -- core, outbox, inbox, ...
    version        integer     NOT NULL,
    script_sha256  bytea       NOT NULL,
    applied_at     timestamptz NOT NULL DEFAULT now(),
    applied_by     text        NOT NULL,
    PRIMARY KEY (component, version)
);
```

The catalog lives in a control database when tenants have their own databases; in shared tenancy it lives beside the other framework tables.

## Data structures: SQL Server

Supported: SQL Server 2019 and later, Azure SQL Database, Azure SQL Managed Instance. Differences from PostgreSQL are shown; omitted tables follow the same shape with the type mapping `uuid` → `binary(16)`, `text` → `varchar(n)` or `nvarchar(n)`, `bytea` → `varbinary(max)`, `timestamptz` → `datetime2(3)` (UTC), `jsonb` → `nvarchar(max)` with `ISJSON` check.

```sql
IF SCHEMA_ID('sinew') IS NULL EXEC('CREATE SCHEMA sinew');

IF OBJECT_ID('sinew.outbox') IS NULL
BEGIN
    CREATE PARTITION FUNCTION pf_idx_outbox (int) AS RANGE RIGHT FOR VALUES (20426, 20427, 20428, 20429);
    CREATE PARTITION SCHEME ps_idx_outbox AS PARTITION pf_idx_outbox ALL TO ([PRIMARY]);

    CREATE TABLE sinew.outbox (
        created_bucket   int             NOT NULL,
        shard            smallint        NOT NULL,
        shard_epoch      smallint        NOT NULL CONSTRAINT df_outbox_epoch DEFAULT 0,
        seq              bigint IDENTITY(1,1) NOT NULL,     -- SQL Server identity is monotonic across sessions
        message_id       binary(16)      NOT NULL,
        tenant_id        varchar(128)    NOT NULL CONSTRAINT df_outbox_tenant DEFAULT '',
        message_type     varchar(200)    NOT NULL,
        contract_version smallint        NOT NULL,
        destination      varchar(200)    NOT NULL,
        topic            varchar(400)    NULL,
        ordering_key     nvarchar(256)   NULL,
        envelope         varbinary(max)  NOT NULL,
        payload          varbinary(max)  NOT NULL,
        payload_hash     binary(16)      NOT NULL,
        trace_parent     varchar(55)     NULL,
        created_at       datetime2(3)    NOT NULL CONSTRAINT df_outbox_created DEFAULT SYSUTCDATETIME(),
        due_at           datetime2(3)    NOT NULL CONSTRAINT df_outbox_due DEFAULT SYSUTCDATETIME(),
        deliver_at       datetime2(3)    NULL,
        status           tinyint         NOT NULL CONSTRAINT df_outbox_status DEFAULT 0,
        claim_owner      varchar(128)    NULL,
        claim_fence      bigint          NULL,
        claim_until      datetime2(3)    NULL,
        attempts         int             NOT NULL CONSTRAINT df_outbox_attempts DEFAULT 0,
        last_error       nvarchar(2000)  NULL,
        sent_at          datetime2(3)    NULL,
        CONSTRAINT pk_outbox PRIMARY KEY CLUSTERED (created_bucket, shard, seq)
    ) ON ps_idx_outbox (created_bucket);

    -- Filtered index; queries must use the literal "status = 0" for it to match
    CREATE INDEX ix_outbox_ready ON sinew.outbox (shard, seq) INCLUDE (claim_fence, claim_until, due_at)
        WHERE status = 0 ON ps_idx_outbox (created_bucket);
    CREATE INDEX ix_outbox_message ON sinew.outbox (message_id) ON ps_idx_outbox (created_bucket);
END;
```

Unlike PostgreSQL, SQL Server's sequence and identity values are handed out in order across sessions, so no special cache setting is needed.

```sql
-- CLAIM
WITH next AS (
    SELECT TOP (@batch) message_id, seq, destination, topic, ordering_key, envelope, payload, trace_parent,
                        claim_owner, claim_fence, claim_until
    FROM sinew.outbox WITH (UPDLOCK, READPAST, ROWLOCK)
    WHERE shard = @shard AND status = 0 AND due_at <= SYSUTCDATETIME()
      AND (claim_fence IS NULL OR claim_fence < @fence OR claim_until < SYSUTCDATETIME())
    ORDER BY seq)
UPDATE next
SET claim_owner = @owner, claim_fence = @fence, claim_until = DATEADD(millisecond, @claim_ttl_ms, SYSUTCDATETIME())
OUTPUT inserted.message_id, inserted.seq, inserted.destination, inserted.topic, inserted.ordering_key,
       inserted.envelope, inserted.payload, inserted.trace_parent;

-- MARK_SENT (ids passed as a table-valued parameter)
UPDATE o SET status = 1, sent_at = SYSUTCDATETIME()
FROM sinew.outbox o JOIN @ids i ON o.message_id = i.message_id
WHERE o.claim_fence = @fence;

-- Inbox: plain insert in the handler transaction; error 2627 or 2601 means "already present"
-- (with XACT_ABORT OFF the transaction survives the duplicate-key error), then read the hash
INSERT INTO sinew.inbox (slot, tenant_id, consumer, message_id, payload_hash) VALUES (@slot, @tenant, @consumer, @id, @hash);

-- Offset checkpoint: completed set stored as varbinary(4000) run-length ranges;
-- read under UPDLOCK, merge in the client, write back in the same transaction
SELECT watermark, completed FROM sinew.offset_checkpoint WITH (UPDLOCK, ROWLOCK)
WHERE consumer = @consumer AND topic = @topic AND partition_id = @partition AND stripe = @stripe AND generation = @generation;
UPDATE sinew.offset_checkpoint SET watermark = @new_w, completed = @new_set, updated_at = SYSUTCDATETIME()
WHERE consumer = @consumer AND topic = @topic AND partition_id = @partition AND stripe = @stripe AND generation = @generation;

-- Idempotency reservation: lock on the key hash, then probe
DECLARE @r int;
EXEC @r = sp_getapplock @Resource = @lock_name, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = @wait_ms;
IF @r < 0 THROW 50409, 'idempotency-wait-timeout', 1;

-- Lease acquire
UPDATE sinew.lease WITH (UPDLOCK, HOLDLOCK)
SET owner = @owner, fencing_token = fencing_token + 1, acquired_at = SYSUTCDATETIME(),
    expires_at = DATEADD(millisecond, @ttl_ms, SYSUTCDATETIME())
OUTPUT inserted.resource, inserted.owner, inserted.fencing_token, inserted.expires_at
WHERE resource = @resource AND expires_at < SYSUTCDATETIME();
-- if no row was updated and none exists:
INSERT INTO sinew.lease (resource, owner, fencing_token, acquired_at, expires_at)
OUTPUT inserted.resource, inserted.owner, inserted.fencing_token, inserted.expires_at
SELECT @resource, @owner, 1, SYSUTCDATETIME(), DATEADD(millisecond, @ttl_ms, SYSUTCDATETIME())
WHERE NOT EXISTS (SELECT 1 FROM sinew.lease WITH (UPDLOCK, HOLDLOCK) WHERE resource = @resource);
```

**Run-length encoding of the completed set** (SQL Server, Cosmos DB, DynamoDB): `version byte (1)`, `varint range count`, then per range `varint gap` (from the previous range's end, the first from the watermark) and `varint length`. `Consumer:MaxOffsetSpan` bounds the encoded size; typical rows stay under 100 bytes.

The inbox uses a partition function over the slot (`RANGE LEFT FOR VALUES (0, 1, ..., slots − 2)`); the receipt table uses one over `expires_bucket`.

## Algorithms: retention and cleanup

| Table | Mechanism | Condition |
|---|---|---|
| `outbox` | PostgreSQL: `ALTER TABLE sinew.outbox DETACH PARTITION ... CONCURRENTLY`, then `DROP TABLE`. SQL Server: `ALTER TABLE ... SWITCH PARTITION n TO sinew.outbox_staging PARTITION n WITH (WAIT_AT_LOW_PRIORITY (MAX_DURATION = 1 MINUTES, ABORT_AFTER_WAIT = SELF))`, truncate the staging table, `MERGE RANGE` | Signal mode: no `ready` row in the partition and the partition is older than `Relay:SentRetention`. CDC mode: the relay's confirmed checkpoint is past the partition's last row |
| `inbox` | `TRUNCATE` of the slot that becomes tomorrow + 1 (PostgreSQL); `TRUNCATE TABLE sinew.inbox WITH (PARTITIONS (n))` (SQL Server) | Daily, by the maintainer holding the `maintenance:{db}` lease |
| `idempotency_receipt` | Drop or switch out partitions whose day has passed | Daily |
| `inbox_key`, `saga_state` (tombstones), `quarantine` (resolved) | Batched delete of 5,000 rows per statement by the expiry index, with a pause between batches | Every `Store:CleanupInterval` (5 minutes) |
| `scheduled_message`, `parked_message`, `park_marker` | Rows are deleted as they are promoted or drained | — |

Partition creation and cleanup run in one maintainer per database, elected with a lease, with `lock_timeout` (PostgreSQL) or low-priority waits (SQL Server) so a long-running query never causes a lock queue on the hot tables. Each step is idempotent.

## Data structures: Cosmos DB

Cosmos DB's transactional batch covers one logical partition of one container. Framework documents that must commit with business data therefore live **in the business container**, distinguished by an `sinewType` property, and use the container's partition key.

- The container uses a hierarchical partition key: `/tenantId` first, then the application's key (`/pk`, for example the customer ID for Orders). The 20 GB logical partition limit then applies per full key, not per tenant.
- The order, its receipt and its outbox documents share `(tenantId, pk)`, so one transactional batch (at most 100 operations and 2 MB) commits them.
- Documents that never join business transactions (leases, checkpoints, quarantine, scheduled messages, tenant catalog) live in a separate `sinew` container.

```json
{
  "id": "0192f3c1-7d2e-7a10-9c4b-5e8f0a1b2c3d",
  "tenantId": "seller-42",
  "pk": "c-8a1f",
  "sinewType": "outbox",
  "shard": 7,
  "messageType": "orders.order-placed",
  "contractVersion": 1,
  "destination": "events",
  "topic": null,
  "orderingKey": "0192f3c1-7d2e-7a10-9c4b-5e8f0a1b2c3d",
  "envelope": "SUQBA...",
  "payload": "eyJvcmRlcklkIjoi...",
  "payloadHash": "q2v7c0L9...",
  "createdAt": "2026-12-05T10:15:30.123Z",
  "ttl": 604800
}
```

| `sinewType` | `id` | Partition key | Concurrency | TTL |
|---|---|---|---|---|
| `outbox` | Message ID | Business key | Create only | `Store:CosmosDb:OutboxTtl` (7 days); the relay alerts when change-feed lag exceeds a quarter of it |
| `receipt` | `receipt:{route}:{callerId}:{keyHash}` | Business key (usually the caller's customer ID) | `InProgress` created with `owner`, `leaseUntil`; completed by replace with `If-Match` on `_etag` in the business batch | Route window |
| `inbox` | `inbox:{consumer}:{messageId}` | The handler's write partition, resolved from the ordering key | Create; conflict (409) means duplicate | `Dedupe:RetentionDays` |
| `saga` | `saga:{sagaType}:{correlationId}` | `(tenantId, correlationId)` | `If-Match` on `_etag`; `version` property mirrors it | Tombstone retention after completion |
| `checkpoint` (container `sinew`) | `{consumer}:{topic}:{partition}:{stripe}` | `/id` | `If-Match`; completed set as run-length base64 | None |
| `lease` (container `sinew`) | Resource | `/id` | `If-Match`; token incremented on takeover | None |

- The relay reads the business container's change feed (latest-version mode) and filters `sinewType = "outbox"`. Latest-version mode does not report deletes, so TTL expiry never looks like a new message.
- Every TTL must exceed the longest tolerated relay outage; otherwise a document could expire before it is relayed. The default of 7 days and the lag alert enforce this.
- A handler that writes outside the inbox document's partition cannot commit atomically with the dedupe record. Startup reports such routes, which must declare `[Dedupe(DedupeStrategy.HandlerIsIdempotent)]` ([idempotency](/guide/durability/idempotency)).
- Payloads are base64 in JSON (about 33% larger), which counts against the 2 MB item limit; see claim-check thresholds in [envelope and codecs](/design/envelope-and-codecs).

## Data structures: DynamoDB

`TransactWriteItems` can span tables in one account and Region, so framework items live in their own tables and still commit with business items (at most 100 items and 4 MB per transaction, shared with the business writes). Item size is limited to 400 KB.

| Table | Partition key (`PK`) | Sort key (`SK`) | Other attributes | Indexes and TTL |
|---|---|---|---|---|
| `sinew_outbox` | `{tenant}#ob#{shard}` | Message ID (UUIDv7 string; sorts by time) | `messageType`, `contractVersion`, `destination`, `topic`, `orderingKey`, `envelope` (B), `payload` (B), `payloadHash` (B), `createdAt` | Sparse GSI `unsent` (`unsentPK` = `{tenant}#unsent#{shard}`, `unsentSK` = message ID), removed after the broker accepts the message; TTL `expiresAt`; DynamoDB Streams `NEW_IMAGE` |
| `sinew_inbox` | `{tenant}#{consumer}` | Message ID or business key | `payloadHash`, `processedAt` | TTL `expiresAt` = retention |
| `sinew_receipt` | `{tenant}#{route}#{caller}` | Client key | `status` (`InProgress`, `Completed`), `ownerToken`, `leaseUntil`, `requestHash`, `statusCode`, `result` (B) | TTL `expiresAt` = window |
| `sinew_saga` | `{tenant}#{sagaType}#{correlationId}` | `state` | `version`, `stage`, `state` (B), `processedIds` (B) | TTL on tombstones |
| `sinew_checkpoint` | `{consumer}#{topic}#{partition}` | Stripe | `generation`, `watermark`, `completed` (B, run-length), `version` | — |
| `sinew_scheduled` | `{tenant}#sched#{dueMinute}#{n}` (n spreads a busy minute) | `{dueAt}#{id}` | As outbox | — |
| `sinew_lease` | Resource | — | `owner`, `fencingToken`, `expiresAt` | — |
| `sinew_quarantine` | `{tenant}#{route}` | Quarantine ID | `reason`, `fingerprint`, `status`, envelope and payload | GSI `byReason` (`{tenant}#{reason}`, quarantined time); TTL after resolution |
| `sinew_tenant` | Tenant ID | — | Catalog attributes | — |

- **Dedupe insert:** a `Put` on `sinew_inbox` with `attribute_not_exists(PK)` inside the handler's `TransactWriteItems`, with `ReturnValuesOnConditionCheckFailure = ALL_OLD` so a cancellation reveals the stored hash (duplicate or `IdConflict`) without another read.
- **Checkpoint merge:** read, merge in the client, conditional `Put` on `generation` and `version`; on condition failure, re-read and merge again (the merge is monotone, so retrying is safe).
- **Lease acquire:** `UpdateItem` with `ADD fencingToken :one SET owner = :o, expiresAt = :e` and condition `attribute_not_exists(PK) OR expiresAt < :now`.
- **TTL is lazy.** DynamoDB deletes expired items in the background, typically within a few days, so every read checks `expiresAt` itself.
- **Stream retention is 24 hours.** The sparse `unsent` index lets a sweeper find and resend items after a longer relay outage ([relay](/design/relay)).
- **Hot partitions.** One partition key value sustains about 1,000 write units per second; the shard count in `PK` spreads a busy tenant's outbox writes.

## MongoDB

MongoDB uses collections with the relational shapes (`sinew_outbox`, `sinew_inbox`, ...) and unique indexes on the same keys, multi-document transactions (which require a replica set or sharded cluster), TTL indexes for expiry (the TTL monitor runs every 60 seconds), and change streams with resume tokens for CDC, bounded by the oplog window. Documents are limited to 16 MB. The MongoDB store is deferred until a team needs it ([other stores](/guide/stores/other-stores)).

## Migrations

1. **Scripts are versioned per component** (`core`, `outbox`, `inbox`, `receipts`, `sagas`, `scheduling`, `quarantine`) and embedded in each store package. Every statement is idempotent (`IF NOT EXISTS`, `OBJECT_ID` checks).
2. **Applying.** `dotnet sinew store migrate` (or `store script` to review and hand to a DBA) takes a migration lock (`pg_advisory_lock` or `sp_getapplock` on `sinew-migrate`), applies missing versions in order and records each in `sinew.schema_version` with its SHA-256. A script whose hash differs from the recorded one is an error.
3. **At startup** the host reads `schema_version` and refuses to start if the database is older than the package's minimum, or newer than its maximum known version by more than one release. `Store:AutoMigrate` (default `false`; `true` in `Development`) applies migrations at startup instead.
4. **Zero downtime** by expand and contract: a release only adds (nullable columns, new tables, indexes built `CONCURRENTLY` or `ONLINE = ON` where the edition supports it), and removal happens in a later release after every instance runs code that no longer uses the object. Details in [versioning and compatibility](/design/versioning-and-compatibility).
5. **EF Core.** Built differently from this plan: `Sinew.Store.EntityFrameworkCore` maps the framework tables in the application's model but excludes them from EF Core migrations, because the commit-order trigger and sequence, filtered indexes and collations cannot be expressed in the model. The package owns an idempotent script (`EfCoreSchema.Script`, `EnsureAsync`) that the application runs at start-up or from a migration with `migrationBuilder.Sql`. Reasoning in [ADR M4](/adr/M4-efcore-store); the built tables are described on the [EF Core message store](/guide/stores/entity-framework-core) page. The DDL below is the design, not what the package creates.
6. **Tenancy.** Schema-per-tenant and database-per-tenant run the same scripts per schema or database, driven by the tenant catalog during onboarding ([multi-tenancy](/design/multi-tenancy)).

## Concurrency and failure analysis

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Two relay workers claim one shard | Lease fencing token; `claim_fence` on rows | Older worker's mark updates fewer rows and stops | A row is marked sent only by the current lease holder |
| Concurrent duplicate deliveries | Primary key on inbox, conditional put | Second transaction sees the duplicate after the first ends | One effect per message per consumer |
| Late commit by a former partition owner | `generation` predicate on the checkpoint | Whole transaction rolls back | Effects and checkpoint commit together or not at all |
| Missing outbox partition | Insert fails | Business transaction fails; alert from partitions-ahead gauge | No message is silently dropped |
| Cleanup contends with hot traffic | Lock timeout or low-priority wait | Step retried later | Cleanup never blocks the request path for longer than the timeout |
| Clock skew between producer and consumer | Inbox slot from the ID's timestamp | Skew metric; dedupe window shifts for that message | Redeliveries of one message hit the same slot |
| Relay down longer than store TTL or stream retention | Change-feed lag alert; sparse unsent index | Sweeper resends from the table | Committed messages are delivered late, not lost |
| PostgreSQL sequence cached per session | Sequence created with `CACHE 1`, drawn under the commit lock | — | `seq` order matches commit order |
| Two stagers commit in the opposite order to the one in which they staged (PostgreSQL) | `seq` is drawn at commit under an advisory lock, so the later commit gets the higher `seq` | — | `seq` order is commit order, and the relay never sends a later `seq` before an earlier one |
| Trigger disabled (`session_replication_role = replica`, `DISABLE TRIGGER`) | A claimed row has a NULL `seq` | The claim throws and names the trigger; an operator re-enables it and assigns `seq` to the affected rows | No row is skipped silently |

## Performance considerations

- **Writes per message.** Signal mode: insert, claim update, mark update, partition drop. CDC mode: insert only. Inbox: one insert (bulk for batches). Offset checkpoint: one row update per transaction.
- **Hot rows** (receipt, checkpoint) are written last in the transaction to shorten lock hold time ([dispatcher and pipeline](/design/dispatcher-and-pipeline)).
- **Index locality.** UUIDv7 keys (and `binary(16)` big-endian on SQL Server) append at the right edge of indexes; `seq` and `created_bucket` keep the outbox clustered by time.
- **Partial and filtered indexes** cover only `ready` rows, so the claim index stays small however large the partition grows.
- **Cleanup** is constant-time per partition or slot, not proportional to row count.

## Configuration

| Key (`Sinew:`) | Default | Meaning |
|---|---|---|
| `Store:Schema` | `sinew` | Schema for framework objects |
| `Store:Outbox:PartitionInterval` | `1.00:00:00` | Outbox partition width |
| `Store:Outbox:PartitionsAhead` | `3` | Partitions created ahead of time |
| `Relay:SentRetention` | Defined in [relay](/design/relay) | How long sent rows stay before their partition can drop |
| `Dedupe:RetentionDays` | `7` | Inbox retention; slots = value + 3 |
| `Idempotency:MaxWindow` | `7.00:00:00` | Bounds receipt partitions |
| `Quarantine:RetentionDays` | `30` | Retention after resolution |
| `Scheduling:OutboxHorizon` | `00:15:00` (signal mode), `00:00:00` (CDC mode) | Delays shorter than this go straight to the outbox |
| `Store:CleanupInterval` | `00:05:00` | Batched-delete cadence |
| `Store:AutoMigrate` | `false` (`true` in `Development`) | Apply migrations at startup |
| `Store:CosmosDb:OutboxTtl` | `7.00:00:00` | TTL of outbox documents |

## Observability

| Signal | Type | Tags |
|---|---|---|
| `sinew.store.partitions_ahead` | Gauge | `table`, `database` |
| `sinew.store.cleanup.duration` | Histogram (s) | `table` |
| `sinew.store.cleanup.blocked` | Counter | `table` (cleanup skipped because rows are still `ready`) |
| `sinew.store.schema_version` | Gauge | `component` |
| `sinew.consumer.clock_skew` | Counter | `consumer` |
| `sinew.outbox.backlog`, `sinew.outbox.oldest_age` | Gauge | `database`, `shard` (emitted by the relay) |

## Testing

- **Store conformance kit:** every store passes the same tests: concurrent claims with fencing, duplicate inbox inserts, checkpoint merges under random completion order, receipt reservation races, lease takeover, cleanup while traffic runs, and cross-tenant leakage.
- **DDL round trip:** migrate an empty database, then apply every historical version in sequence; both paths must produce the same catalog.
- **Upgrade under load:** run version N traffic while migrating to N + 1, then switch code, then contract.
- **Property-based:** the persisted checkpoint never covers an uncommitted offset and never loses a committed one.
- **Partition maintenance simulation:** advance a fake clock across many days with a stopped relay and assert no partition holding `ready` rows is dropped.

## Open questions

- Whether a ring layout should also replace day partitions for the outbox, to remove partition DDL from runtime entirely.
- Whether `inbox_key` needs time partitioning for producers with very high business-key volume.
- Cosmos DB outbox TTL at insert versus a patch after send (safer, one extra write per message).

## Related

- [Stores](/guide/stores/)
- [PostgreSQL store](/guide/stores/postgresql)
- [SQL Server store](/guide/stores/sql-server)
- [Cosmos DB store](/guide/stores/cosmos-db)
- [DynamoDB store](/guide/stores/dynamodb)
- [Relay design](/design/relay)
- [Consumer host design](/design/consumer-host)
