CREATE SCHEMA IF NOT EXISTS {{qschema}};

CREATE TABLE IF NOT EXISTS {{qschema}}.schema_version (
    component  text        PRIMARY KEY,
    version    integer     NOT NULL,
    applied_at timestamptz NOT NULL
);

-- Assigned by outbox_assign_sequence at commit, not at insert, so sequence order is commit order (see below).
CREATE SEQUENCE IF NOT EXISTS {{qschema}}.outbox_sequence;

-- Message IDs are text, not uuid: an ID is an opaque string of at most 128 characters on the wire. The saga "id" stays a uuid:
-- it names an instance and never travels.
-- One row per staged message. "sequence" orders rows within a shard and is NULL until the staging transaction commits.
-- Rows stay after sending (status 1) until retention removes them; "sent_at" is when the relay marked the row sent, which is
-- what the retention age counts from. It is NULL on rows sent before the column existed; retention counts those from due_at.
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
    CONSTRAINT outbox_message_unique UNIQUE (tenant, message_id),
    CONSTRAINT outbox_sequence_unique UNIQUE (sequence)
);
CREATE INDEX IF NOT EXISTS outbox_ready ON {{qschema}}.outbox (shard, sequence) WHERE status = 0;
CREATE INDEX IF NOT EXISTS outbox_message_id ON {{qschema}}.outbox (message_id);

-- Columns added after the first layout of this schema version. CREATE TABLE IF NOT EXISTS keeps an older table as it is, so a
-- database created earlier gets them here. Each ALTER is guarded: ALTER TABLE takes an exclusive lock even when the column
-- exists, and this script runs on every start.
DO $do$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = '{{schema}}' AND table_name = 'outbox' AND column_name = 'sent_at') THEN
        ALTER TABLE {{qschema}}.outbox ADD COLUMN sent_at timestamptz NULL;
    END IF;
END
$do$;
-- Lets retention find the oldest sent rows without scanning the table. The index covers sent rows only, so the live part of the
-- outbox pays nothing for it.
CREATE INDEX IF NOT EXISTS outbox_sent ON {{qschema}}.outbox ((COALESCE(sent_at, due_at))) WHERE status = 1;

-- Why the sequence is assigned at commit. A sequence taken at insert orders rows by when each transaction staged, but the
-- relay sees rows in the order the transactions commit, so a later sequence can become visible before an earlier one. The
-- relay would then send them out of sequence order. Taking the sequence in a deferred trigger, under a lock that lasts
-- until the transaction ends, makes sequence order equal commit order: the next holder of the lock draws its number only
-- after the previous transaction is visible, so no row can appear with a lower sequence than one already visible.
-- The lock is database-wide for this outbox, not per shard: two transactions that stage on two shards in opposite
-- order would otherwise deadlock at commit. Transactions that stage nothing never take it.
CREATE OR REPLACE FUNCTION {{qschema}}.outbox_assign_sequence() RETURNS trigger LANGUAGE plpgsql AS $fn$
BEGIN
    PERFORM pg_advisory_xact_lock(1397509463, hashtext('{{qschema}}.outbox'));
    UPDATE {{qschema}}.outbox SET sequence = nextval('{{qschema}}.outbox_sequence') WHERE tenant = NEW.tenant AND message_id = NEW.message_id;
    RETURN NULL;
END
$fn$;

-- Deferred triggers of one transaction fire at commit in insertion order, so a transaction's own rows keep their staging order.
-- Created only when missing: CREATE OR REPLACE TRIGGER would lock the outbox against writers on every start.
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

-- One row per (tenant, consumer, message). The primary key is the dedupe check: a concurrent insert waits for the first transaction.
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

CREATE TABLE IF NOT EXISTS {{qschema}}.saga (
    tenant               text        NOT NULL DEFAULT '',
    saga_type            text        NOT NULL,
    correlation_id       text        NOT NULL,
    id                   uuid        NOT NULL,
    version              integer     NOT NULL,
    status               smallint    NOT NULL DEFAULT 0,
    state_schema_version integer     NOT NULL DEFAULT 1,
    state                bytea       NOT NULL,
    recent_message_ids   text[]      NOT NULL DEFAULT '{}',
    timeout_id           text        NULL,
    timeout_generation   integer     NOT NULL DEFAULT 0,
    completed_at         timestamptz NULL,
    purge_after          timestamptz NULL,
    PRIMARY KEY (tenant, saga_type, correlation_id)
);
CREATE INDEX IF NOT EXISTS saga_purge ON {{qschema}}.saga (purge_after) WHERE status = 1;

-- Idempotency receipts. The primary key is the duplicate check: a concurrent claim of the same key waits for the first
-- transaction (INSERT ... ON CONFLICT), then sees its outcome. "result" is NULL between claim and completion, inside one
-- transaction. Rows past expires_at are ignored by claims and deleted by retention.
CREATE TABLE IF NOT EXISTS {{qschema}}.receipt (
    tenant       text        NOT NULL DEFAULT '',
    scope        text        NOT NULL,
    key          text        NOT NULL,
    request_hash bytea       NOT NULL,
    result       bytea       NULL,
    expires_at   timestamptz NOT NULL,
    PRIMARY KEY (tenant, scope, key)
);
CREATE INDEX IF NOT EXISTS receipt_expiry ON {{qschema}}.receipt (expires_at);

-- Messages a consumer refused, parked until an operator replays or discards them. "payload" is stored as received, so an
-- encrypted payload stays encrypted. The partial unique index is the duplicate check: a message redelivered after its
-- quarantine was written but not its settlement is not quarantined twice, while it is active. Rows with no message_id
-- (an unreadable envelope) are not constrained. status: 0 active, 1 replayed, 2 discarded. A resolved row keeps who resolved it and the
-- time, the audit trail, and stays until retention deletes it (never an active row).
CREATE TABLE IF NOT EXISTS {{qschema}}.quarantine (
    quarantine_id  text        PRIMARY KEY,
    tenant         text        NOT NULL DEFAULT '',
    consumer       text        NOT NULL,
    message_id     text        NULL,
    reason         text        NOT NULL,
    description    text        NULL,
    delivery_count integer     NOT NULL,
    envelope       bytea       NOT NULL,
    payload        bytea       NOT NULL,
    quarantined_at timestamptz NOT NULL,
    status         smallint    NOT NULL DEFAULT 0,
    resolved_at    timestamptz NULL,
    resolved_by    text        NULL,
    resolution_note text       NULL
);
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
CREATE INDEX IF NOT EXISTS quarantine_resolved ON {{qschema}}.quarantine (resolved_at) WHERE status <> 0;
CREATE UNIQUE INDEX IF NOT EXISTS quarantine_active_message ON {{qschema}}.quarantine (tenant, consumer, message_id) WHERE status = 0 AND message_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS quarantine_listing ON {{qschema}}.quarantine (quarantined_at, quarantine_id);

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
