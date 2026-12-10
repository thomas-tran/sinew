---
title: Outbox runbook
description: Symptoms, checks and fixes for a stuck or failing outbox relay shard.
type: operations
area: operations
verified: 5457b84
---

# Runbook: a blocked outbox shard

Use this page when the relay check reports `shards_failing` above 0, the gauge `sinew.relay.shards.failing` is above 0, or log event 102 appears: "cannot prepare a row of outbox shard N for sending".

## What it means

The relay claimed a batch from one shard and could not turn one of its rows into a message, usually because the stored envelope cannot be read. The relay does not skip the row: a later row with the same ordering key would overtake it. It gives the batch back, backs the shard off, logs event 102 with the exception, and counts `sinew.relay.shard.failures` with the `sinew.shard` tag. **Only that shard is blocked.** The other shards keep sending. Outbox rows have no quarantine.

Two causes look the same from the outside:

| Cause | How to tell | Fix |
|---|---|---|
| A row written by a newer build (envelope version above what this relay reads) | The error text names an envelope version. It appears during a rolling upgrade, on instances that still run the old build | Finish the upgrade. Do not delete the row; it is good data |
| A damaged row | The error text says the envelope is not valid, and it does not go away after the upgrade | Remove the row as below. The message in it is lost unless the application can send it again |

## Steps

1. **Find the row.** For an unreadable envelope, the exception in log event 102 names the message ID. Note the shard number from the log line or the `sinew.shard` tag of `sinew.relay.shard.failures`.
2. **Inspect it.** The examples are PostgreSQL with the default schema `sinew`. The EF Core store uses the same table and column names; use your own schema name and SQL Server syntax there.

   ```sql
   SELECT message_id, shard, sequence, destination, message_type, contract_version, attempts, last_error, encode(envelope, 'hex') AS envelope_hex
   FROM sinew.outbox
   WHERE message_id = '<id from the log>';
   ```

   Rows given back by the relay carry `last_error = 'unpreparable-row'` and a higher `attempts`. That is true for every row of the batch the relay claimed, not only the damaged one, so use the log for the ID.
3. **Decide.** A newer-build row: upgrade the relay and stop here. A damaged row: continue.
4. **Keep a copy, then remove it.** Removing the row loses that message. The consumers' inbox cannot restore it.

   ```sql
   CREATE TABLE IF NOT EXISTS sinew.outbox_removed AS SELECT * FROM sinew.outbox WITH NO DATA;
   INSERT INTO sinew.outbox_removed SELECT * FROM sinew.outbox WHERE message_id = '<id>';
   DELETE FROM sinew.outbox WHERE message_id = '<id>';
   ```

   Do this in one transaction. The table's key is the tenant and the message ID, so add `AND tenant = '<tenant>'` if two tenants can use one ID. If the message used an ordering key, the rows behind it are sent next, without it. Decide first whether the application must resend the lost message.
5. **Check recovery.** At the next attempt after the backoff (30 seconds at most with the default `BackoffMax`) the relay claims the shard again. `sinew.relay.shards.failing` returns to 0 and the relay check turns healthy. If another row in the shard is also damaged, repeat from step 1.

## Alerts to set

- `sinew.relay.shards.failing` above 0 for more than a few minutes.
- A rising rate of `sinew.relay.shard.failures`.
- The relay health check, which is unhealthy while a shard is blocked.

## Limits

- The relay blocks the shard until a person acts. Skipping or parking the row (an outbox quarantine) is deferred until after 1.0 by an owner decision.
- Other relay failures are different: a broker outage backs the shard off and recovers by itself, and a store outage fails the whole cycle. See [failure behaviour](/guide/operations/failure-behaviour).
