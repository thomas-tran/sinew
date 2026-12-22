IF SCHEMA_ID(N'sinew') IS NULL EXEC(N'CREATE SCHEMA [sinew]');

IF OBJECT_ID(N'[sinew].schema_version', N'U') IS NULL
    CREATE TABLE [sinew].schema_version (
        component  nvarchar(64)   NOT NULL CONSTRAINT schema_version_pk PRIMARY KEY,
        version    int            NOT NULL,
        applied_at datetimeoffset NOT NULL
    );

-- Values are reserved by the client just before COMMIT, under an exclusive application lock (ADR M4).
IF OBJECT_ID(N'[sinew].outbox_sequence', N'SO') IS NULL
    CREATE SEQUENCE [sinew].outbox_sequence AS bigint START WITH 1 INCREMENT BY 1;

-- One row per staged message. "sequence" orders rows within a shard and is NULL until the staging transaction is about to
-- commit. Rows stay after sending (status 1) until retention removes them. message_id is text: an ID is an opaque string on the wire (broker IDs run to 128 characters).
-- LOCK_ESCALATION = DISABLE: a transaction that stages thousands of rows must not take a table lock, which would make
-- READPAST claims and the sequence step wait on it.
IF OBJECT_ID(N'[sinew].outbox', N'U') IS NULL
BEGIN
    CREATE TABLE [sinew].outbox (
        sequence         bigint         NULL,
        message_id       nvarchar(128)  COLLATE Latin1_General_100_BIN2 NOT NULL,
        tenant           nvarchar(128)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT outbox_tenant_default DEFAULT N'',
        message_type     nvarchar(256)  NOT NULL,
        contract_version int            NOT NULL,
        destination      nvarchar(256)  NOT NULL,
        topic            nvarchar(512)  NULL,
        ordering_key     nvarchar(512)  NULL,
        shard            int            NOT NULL,
        envelope         varbinary(max) NOT NULL,
        payload          varbinary(max) NOT NULL,
        payload_hash     varbinary(64)  NOT NULL,
        due_at           datetimeoffset NOT NULL,
        status           smallint       NOT NULL CONSTRAINT outbox_status_default DEFAULT 0,
        claim_owner      nvarchar(256)  NULL,
        claim_fence      bigint         NULL,
        claim_until      datetimeoffset NULL,
        attempts         int            NOT NULL CONSTRAINT outbox_attempts_default DEFAULT 0,
        last_error       nvarchar(max)  NULL,
        sent_at          datetimeoffset NULL,
        stage_ordinal    bigint         NOT NULL CONSTRAINT outbox_ordinal_default DEFAULT 0,
        CONSTRAINT outbox_message_unique PRIMARY KEY CLUSTERED (tenant, message_id)
    );
    ALTER TABLE [sinew].outbox SET (LOCK_ESCALATION = DISABLE);
END;

-- Added after the first layout of this schema version: a database created earlier gets the column here. The index goes through
-- EXEC because a batch that names a column the table does not have yet fails to compile, before the ALTER above it has run.
IF COL_LENGTH(N'[sinew].outbox', N'sent_at') IS NULL
    ALTER TABLE [sinew].outbox ADD sent_at datetimeoffset NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[sinew].outbox') AND name = N'outbox_sent')
    EXEC(N'CREATE INDEX outbox_sent ON [sinew].outbox (sent_at) WHERE status = 1');

-- Filtered, because a UNIQUE constraint on SQL Server treats all NULLs as one value, and many rows wait with no sequence.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[sinew].outbox') AND name = N'outbox_sequence_unique')
    CREATE UNIQUE INDEX outbox_sequence_unique ON [sinew].outbox (sequence) WHERE sequence IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[sinew].outbox') AND name = N'outbox_ready')
    CREATE INDEX outbox_ready ON [sinew].outbox (shard, sequence) WHERE status = 0;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[sinew].outbox') AND name = N'outbox_message_id')
    CREATE INDEX outbox_message_id ON [sinew].outbox (message_id);

IF OBJECT_ID(N'[sinew].inbox', N'U') IS NULL
    CREATE TABLE [sinew].inbox (
        tenant       nvarchar(128)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT inbox_tenant_default DEFAULT N'',
        consumer     nvarchar(256)  COLLATE Latin1_General_100_BIN2 NOT NULL,
        message_id   nvarchar(128)  COLLATE Latin1_General_100_BIN2 NOT NULL,
        payload_hash varbinary(64)  NOT NULL,
        handled_at   datetimeoffset NOT NULL,
        CONSTRAINT inbox_pk PRIMARY KEY NONCLUSTERED (tenant, consumer, message_id)
    );

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[sinew].inbox') AND name = N'inbox_handled')
    CREATE INDEX inbox_handled ON [sinew].inbox (handled_at);

-- Messages a consumer refused, parked until an operator replays or discards them. status: 0 active, 1 replayed, 2 discarded. The
-- filtered unique index stops a message redelivered before its settlement from being parked twice while it is active.
IF OBJECT_ID(N'[sinew].quarantine', N'U') IS NULL
    CREATE TABLE [sinew].quarantine (
        quarantine_id   nvarchar(128)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT quarantine_pk PRIMARY KEY,
        tenant          nvarchar(128)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT quarantine_tenant_default DEFAULT N'',
        consumer        nvarchar(256)  COLLATE Latin1_General_100_BIN2 NOT NULL,
        message_id      nvarchar(128)  COLLATE Latin1_General_100_BIN2 NULL,
        reason          nvarchar(256)  NOT NULL,
        description     nvarchar(max)  NULL,
        delivery_count  int            NOT NULL,
        envelope        varbinary(max) NOT NULL,
        payload         varbinary(max) NOT NULL,
        quarantined_at  datetimeoffset NOT NULL,
        status          smallint       NOT NULL CONSTRAINT quarantine_status_default DEFAULT 0,
        resolved_at     datetimeoffset NULL,
        resolved_by     nvarchar(256)  NULL,
        resolution_note nvarchar(max)  NULL
    );
-- Columns added after the first layout of this schema version, guarded like sent_at above.
IF COL_LENGTH(N'[sinew].quarantine', N'resolved_by') IS NULL
    ALTER TABLE [sinew].quarantine ADD resolved_by nvarchar(256) NULL;
IF COL_LENGTH(N'[sinew].quarantine', N'resolution_note') IS NULL
    ALTER TABLE [sinew].quarantine ADD resolution_note nvarchar(max) NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[sinew].quarantine') AND name = N'quarantine_active_message')
    CREATE UNIQUE INDEX quarantine_active_message ON [sinew].quarantine (tenant, consumer, message_id) WHERE status = 0 AND message_id IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[sinew].quarantine') AND name = N'quarantine_listing')
    CREATE INDEX quarantine_listing ON [sinew].quarantine (quarantined_at, quarantine_id);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[sinew].quarantine') AND name = N'quarantine_resolved')
    CREATE INDEX quarantine_resolved ON [sinew].quarantine (resolved_at) WHERE status <> 0;

-- The inbox and saga keys can exceed the 900 bytes a clustered index allows, so their primary keys are nonclustered (limit 1,700 bytes).
-- recent_message_ids is a JSON array of message IDs.
IF OBJECT_ID(N'[sinew].saga', N'U') IS NULL
    CREATE TABLE [sinew].saga (
        tenant               nvarchar(128)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT saga_tenant_default DEFAULT N'',
        saga_type            nvarchar(256)  COLLATE Latin1_General_100_BIN2 NOT NULL,
        correlation_id       nvarchar(256)  COLLATE Latin1_General_100_BIN2 NOT NULL,
        id                   nvarchar(128)  NOT NULL,
        version              int            NOT NULL,
        status               smallint       NOT NULL CONSTRAINT saga_status_default DEFAULT 0,
        state_schema_version int            NOT NULL CONSTRAINT saga_schema_default DEFAULT 1,
        state                varbinary(max) NOT NULL,
        recent_message_ids   nvarchar(max)  NOT NULL CONSTRAINT saga_recent_default DEFAULT N'[]',
        timeout_id           nvarchar(128)  NULL,
        timeout_generation   int            NOT NULL CONSTRAINT saga_generation_default DEFAULT 0,
        completed_at         datetimeoffset NULL,
        purge_after          datetimeoffset NULL,
        CONSTRAINT saga_pk PRIMARY KEY NONCLUSTERED (tenant, saga_type, correlation_id)
    );
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[sinew].saga') AND name = N'saga_purge')
    CREATE INDEX saga_purge ON [sinew].saga (purge_after) WHERE status = 1;

-- Idempotency receipts. "result" is NULL between claim and completion, inside one transaction. Rows past expires_at are ignored by claims.
-- The key columns together stay under the 1,700 bytes a nonclustered index allows.
IF OBJECT_ID(N'[sinew].receipt', N'U') IS NULL
    CREATE TABLE [sinew].receipt (
        tenant       nvarchar(128)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT receipt_tenant_default DEFAULT N'',
        scope        nvarchar(450)  COLLATE Latin1_General_100_BIN2 NOT NULL,
        receipt_key  nvarchar(256)  COLLATE Latin1_General_100_BIN2 NOT NULL,
        request_hash varbinary(max) NOT NULL,
        result       varbinary(max) NULL,
        expires_at   datetimeoffset NOT NULL,
        CONSTRAINT receipt_pk PRIMARY KEY NONCLUSTERED (tenant, scope, receipt_key)
    );
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[sinew].receipt') AND name = N'receipt_expiry')
    CREATE INDEX receipt_expiry ON [sinew].receipt (expires_at);

-- Recurring schedule state, one row per schedule name. "version" is the compare-and-set token of an advance.
IF OBJECT_ID(N'[sinew].recurring', N'U') IS NULL
    CREATE TABLE [sinew].recurring (
        name           nvarchar(256)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT recurring_pk PRIMARY KEY,
        schedule       nvarchar(max)  COLLATE Latin1_General_100_BIN2 NOT NULL,
        next_due       datetimeoffset NOT NULL,
        last_fired_due datetimeoffset NULL,
        version        int            NOT NULL CONSTRAINT recurring_version_default DEFAULT 0
    );
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[sinew].recurring') AND name = N'recurring_due')
    CREATE INDEX recurring_due ON [sinew].recurring (next_due);

-- "fence" only ever grows: every new acquisition increments it, a renewal keeps it.
IF OBJECT_ID(N'[sinew].lease', N'U') IS NULL
    CREATE TABLE [sinew].lease (
        resource   nvarchar(256)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT lease_pk PRIMARY KEY,
        owner      nvarchar(256)  COLLATE Latin1_General_100_BIN2 NOT NULL,
        fence      bigint         NOT NULL,
        expires_at datetimeoffset NOT NULL
    );
