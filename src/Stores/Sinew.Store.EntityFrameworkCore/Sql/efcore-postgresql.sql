CREATE SCHEMA IF NOT EXISTS {{qschema}};

CREATE TABLE IF NOT EXISTS {{qschema}}.schema_version (
    component  text        PRIMARY KEY,
    version    integer     NOT NULL,
    applied_at timestamptz NOT NULL
);

-- Assigned by outbox_assign_sequence at commit, not at insert, so sequence order is commit order (ADR M2).
CREATE SEQUENCE IF NOT EXISTS {{qschema}}.outbox_sequence;

-- One row per staged message. "sequence" orders rows within a shard and is NULL until the staging transaction commits.
-- Rows stay after sending (status 1) until retention removes them. message_id is text: an ID is an opaque string on the wire.
CREATE TABLE IF NOT EXISTS {{qschema}}.outbox (
    sequence         bigint      NULL,
    message_id       text        NOT NULL,
    tenant           text        NOT NULL DEFAULT '',
    message_type     text        NOT NULL,
    contract_version integer     NOT NULL,
    destination      text        NOT NULL,
    topic            text        NULL,
    ordering_key     text        NULL,
    shard            integer     NOT NULL,
    envelope         bytea       NOT NULL,
    payload          bytea       NOT NULL,
    payload_hash     bytea       NOT NULL,
    due_at           timestamptz NOT NULL,
    status           smallint    NOT NULL DEFAULT 0,
    claim_owner      text        NULL,
    claim_fence      bigint      NULL,
    claim_until      timestamptz NULL,
    attempts         integer     NOT NULL DEFAULT 0,
    last_error       text        NULL,
    sent_at          timestamptz NULL,
    stage_ordinal    bigint      NOT NULL DEFAULT 0,
    CONSTRAINT outbox_message_unique UNIQUE (tenant, message_id),
    CONSTRAINT outbox_sequence_unique UNIQUE (sequence)
);
CREATE INDEX IF NOT EXISTS outbox_ready ON {{qschema}}.outbox (shard, sequence) WHERE status = 0;
CREATE INDEX IF NOT EXISTS outbox_message_id ON {{qschema}}.outbox (message_id);

-- Added after the first layout of this schema version. A database created earlier gets the column here; the ALTER is guarded
-- because it takes an exclusive lock even when the column exists, and this script runs on every start.
DO $do$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = '{{schema}}' AND table_name = 'outbox' AND column_name = 'sent_at') THEN
        ALTER TABLE {{qschema}}.outbox ADD COLUMN sent_at timestamptz NULL;
    END IF;
END
$do$;
-- Lets retention find the oldest sent rows. Rows sent before sent_at existed count from due_at.
CREATE INDEX IF NOT EXISTS outbox_sent ON {{qschema}}.outbox ((COALESCE(sent_at, due_at))) WHERE status = 1;
-- Lets the trigger find the rows still waiting for a sequence without scanning the table.
CREATE INDEX IF NOT EXISTS outbox_unsequenced ON {{qschema}}.outbox (stage_ordinal) WHERE sequence IS NULL;

-- The sequence is drawn at commit, under a lock that lasts until the transaction ends, so the next stager draws only after
-- the previous transaction is visible. One lock per outbox, not per shard: opposite-order staging on two shards would deadlock.
-- The first firing in a transaction numbers every row still without a sequence, in staging order (stage_ordinal), because EF Core
-- inserts a batch in primary key order, not in the order the rows were added. Rows visible with a NULL sequence are this
-- transaction's own: other transactions' uncommitted rows are invisible, and committed rows always have one. Later firings find nothing.
CREATE OR REPLACE FUNCTION {{qschema}}.outbox_assign_sequence() RETURNS trigger LANGUAGE plpgsql AS $fn$
DECLARE
    n bigint;
    first_value bigint;
BEGIN
    PERFORM pg_advisory_xact_lock(1397509463, hashtext('{{schema}}.outbox'));
    SELECT count(*) INTO n FROM {{qschema}}.outbox WHERE sequence IS NULL;
    IF n = 0 THEN
        RETURN NULL;
    END IF;
    first_value := nextval('{{qschema}}.outbox_sequence');
    PERFORM setval('{{qschema}}.outbox_sequence', first_value + n - 1);
    UPDATE {{qschema}}.outbox o SET sequence = first_value + r.rn - 1
    FROM (SELECT tenant, message_id, row_number() OVER (ORDER BY stage_ordinal, ctid) AS rn FROM {{qschema}}.outbox WHERE sequence IS NULL) r
    WHERE o.tenant = r.tenant AND o.message_id = r.message_id;
    RETURN NULL;
END
$fn$;

-- Deferred triggers of one transaction fire at commit in insertion order. Created only when missing: CREATE OR REPLACE TRIGGER
-- would lock the outbox against writers on every start.
DO $do$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgname = 'outbox_assign_sequence' AND tgrelid = '{{qschema}}.outbox'::regclass) THEN
        CREATE CONSTRAINT TRIGGER outbox_assign_sequence
            AFTER INSERT ON {{qschema}}.outbox
            DEFERRABLE INITIALLY DEFERRED
            FOR EACH ROW EXECUTE FUNCTION {{qschema}}.outbox_assign_sequence();
    END IF;
END
$do$;

CREATE TABLE IF NOT EXISTS {{qschema}}.inbox (
    tenant       text        NOT NULL DEFAULT '',
    consumer     text        NOT NULL,
    message_id   text        NOT NULL,
    payload_hash bytea       NOT NULL,
    handled_at   timestamptz NOT NULL,
    PRIMARY KEY (tenant, consumer, message_id)
);
-- Lets retention find records past the dedupe window.
CREATE INDEX IF NOT EXISTS inbox_handled ON {{qschema}}.inbox (handled_at);

-- Messages a consumer refused, parked until an operator replays or discards them (see the PostgreSQL store). status: 0 active,
-- 1 replayed, 2 discarded. The partial unique index stops a message redelivered before its settlement from being parked twice.
CREATE TABLE IF NOT EXISTS {{qschema}}.quarantine (
    quarantine_id   text        PRIMARY KEY,
    tenant          text        NOT NULL DEFAULT '',
    consumer        text        NOT NULL,
    message_id      text        NULL,
    reason          text        NOT NULL,
    description     text        NULL,
    delivery_count  integer     NOT NULL,
    envelope        bytea       NOT NULL,
    payload         bytea       NOT NULL,
    quarantined_at  timestamptz NOT NULL,
    status          smallint    NOT NULL DEFAULT 0,
    resolved_at     timestamptz NULL,
    resolved_by     text        NULL,
    resolution_note text        NULL
);
-- Columns added after the first layout of this schema version, guarded like sent_at above.
DO $do$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = '{{schema}}' AND table_name = 'quarantine' AND column_name = 'resolved_by') THEN
        ALTER TABLE {{qschema}}.quarantine ADD COLUMN resolved_by text NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = '{{schema}}' AND table_name = 'quarantine' AND column_name = 'resolution_note') THEN
        ALTER TABLE {{qschema}}.quarantine ADD COLUMN resolution_note text NULL;
    END IF;
END
$do$;
CREATE UNIQUE INDEX IF NOT EXISTS quarantine_active_message ON {{qschema}}.quarantine (tenant, consumer, message_id) WHERE status = 0 AND message_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS quarantine_listing ON {{qschema}}.quarantine (quarantined_at, quarantine_id);
CREATE INDEX IF NOT EXISTS quarantine_resolved ON {{qschema}}.quarantine (resolved_at) WHERE status <> 0;

-- recent_message_ids is a JSON array of message IDs.
CREATE TABLE IF NOT EXISTS {{qschema}}.saga (
    tenant               text        NOT NULL DEFAULT '',
    saga_type            text        NOT NULL,
    correlation_id       text        NOT NULL,
    id                   text        NOT NULL,
    version              integer     NOT NULL,
    status               smallint    NOT NULL DEFAULT 0,
    state_schema_version integer     NOT NULL DEFAULT 1,
    state                bytea       NOT NULL,
    recent_message_ids   text        NOT NULL DEFAULT '[]',
    timeout_id           text        NULL,
    timeout_generation   integer     NOT NULL DEFAULT 0,
    completed_at         timestamptz NULL,
    purge_after          timestamptz NULL,
    PRIMARY KEY (tenant, saga_type, correlation_id)
);
CREATE INDEX IF NOT EXISTS saga_purge ON {{qschema}}.saga (purge_after) WHERE status = 1;

-- Idempotency receipts. The primary key is the duplicate check: a concurrent claim of the same key waits for the first transaction, then
-- sees its outcome. "result" is NULL between claim and completion, inside one transaction. Rows past expires_at are ignored by claims.
CREATE TABLE IF NOT EXISTS {{qschema}}.receipt (
    tenant       text        NOT NULL DEFAULT '',
    scope        text        NOT NULL,
    receipt_key  text        NOT NULL,
    request_hash bytea       NOT NULL,
    result       bytea       NULL,
    expires_at   timestamptz NOT NULL,
    PRIMARY KEY (tenant, scope, receipt_key)
);
CREATE INDEX IF NOT EXISTS receipt_expiry ON {{qschema}}.receipt (expires_at);

-- Recurring schedule state, one row per schedule name. "version" is the compare-and-set token of an advance.
CREATE TABLE IF NOT EXISTS {{qschema}}.recurring (
    name           text        PRIMARY KEY,
    schedule       text        NOT NULL,
    next_due       timestamptz NOT NULL,
    last_fired_due timestamptz NULL,
    version        integer     NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS recurring_due ON {{qschema}}.recurring (next_due);

-- "fence" only ever grows: every new acquisition increments it, a renewal keeps it.
CREATE TABLE IF NOT EXISTS {{qschema}}.lease (
    resource   text        PRIMARY KEY,
    owner      text        NOT NULL,
    fence      bigint      NOT NULL,
    expires_at timestamptz NOT NULL
);
