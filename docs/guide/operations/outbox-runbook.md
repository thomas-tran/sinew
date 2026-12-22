---
title: Outbox runbook
description: Symptoms, checks and fixes for a blocked outbox relay shard, and what to do with a parked outbox row.
type: operations
area: operations
verified: d6af5f1
---

# Runbook: a blocked outbox shard

Use this page when the relay check reports `shards_failing` above 0, the gauge `sinew.relay.shards.failing` is above 0, or log event 102 appears: "cannot prepare a row of outbox shard N for sending". For log event 106, "moved a damaged row of outbox shard N to the quarantine", go to [a parked row](#a-parked-row).

## What it means

The relay claimed a batch from one shard and could not turn one of its rows into a message, usually because the stored envelope cannot be read. The relay does not skip the row: a later row with the same ordering key would overtake it. It gives the batch back, backs the shard off, logs event 102 with the exception, and counts `sinew.relay.shard.failures` with the `sinew.shard` tag. **Only that shard is blocked.** The other shards keep sending. A relay with the [outbox quarantine](/guide/durability/quarantine#outbox-rows) on moves a damaged row out of the way instead; it is off by default.

Two causes look the same from the outside:

| Cause | How to tell | Fix |
|---|---|---|
| A row written by a newer build (envelope version above what this relay reads) | The error text says that a version, algorithm or scheme of the envelope "is not supported". It appears during a rolling upgrade, on instances that still run the old build | Finish the upgrade. Do not delete the row; it is good data |
| A damaged row | The error text says something else about the envelope, for example "is not valid JSON", and it does not go away after the upgrade | Remove the row as below. The message in it is lost unless the application can send it again |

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

Steps 2 to 4 remove a row by hand. If no message of the row's ordering key depends on it, you can turn the outbox quarantine on instead and restart the relay: it parks the damaged row at its next attempt, keeps every byte of it, and the shard goes on.

## A parked row

With `UnreadableRows = UnreadableRowPolicy.Quarantine`, log event 106 and the counter `sinew.relay.rows.quarantined` say that the relay moved a damaged row to the quarantine. The shard is not blocked. The message was **not sent**, and later messages of its ordering key were sent without it.

1. **Find the record.** The log line has the quarantine ID. To list them all:

   ```bash
   sinew quarantine list --reason UnreadableOutboxRow --url https://orders.example.com/sinew/quarantine
   ```

2. **Decide.**

   | Situation | Do |
   |---|---|
   | The application can send the message again, or later messages of the key made it obsolete | Let the application send it, then discard the record: `sinew quarantine discard <id> --note "..."` |
   | The message is still needed and its envelope can be repaired | Repair it as below, then release it: `sinew quarantine replay <id>` |

   A released row keeps its message ID and gets a new place at the end of the outbox. For an ordered key, first check that the consumer can take the message after the later ones.
3. **Read the stored envelope.** The `envelope` column of the record is JSON that describes the whole outbox row; its `envelope` property is the damaged envelope in Base64. The payload is in the `payload` column, unchanged.

   ```sql
   -- PostgreSQL: the damaged envelope as text
   SELECT encode(decode(convert_from(envelope, 'UTF8')::jsonb ->> 'envelope', 'base64'), 'escape')
   FROM sinew.quarantine WHERE quarantine_id = '<id>';
   ```

   ```sql
   -- SQL Server: the damaged envelope in Base64
   SELECT row.envelope
   FROM sinew.quarantine CROSS APPLY OPENJSON(CAST(quarantine.envelope AS varchar(max))) WITH (envelope varchar(max)) AS row
   WHERE quarantine_id = '<id>';
   ```

4. **Write the repaired envelope.** Compare it with the `envelope` column of a healthy row of the same message type in `sinew.outbox`. Keep the row's own `id` and tenant: a release refuses an envelope that names another message or tenant. Run the statement in a transaction and check that it changed one row.

   ```sql
   -- PostgreSQL
   UPDATE sinew.quarantine
   SET envelope = convert_to(jsonb_set(convert_from(envelope, 'UTF8')::jsonb, '{envelope}',
           to_jsonb(encode(convert_to('<repaired envelope JSON>', 'UTF8'), 'base64')))::text, 'UTF8')
   WHERE quarantine_id = '<id>' AND status = 0;
   ```

   ```sql
   -- SQL Server; the new value is the repaired envelope as UTF-8 in Base64
   UPDATE sinew.quarantine
   SET envelope = CAST(CAST(JSON_MODIFY(CAST(envelope AS varchar(max)), '$.envelope', '<Base64>') AS varchar(max)) AS varbinary(max))
   WHERE quarantine_id = '<id>' AND status = 0;
   ```

5. **Release it** with `sinew quarantine replay <id>`, or `QuarantineService.ReplayAsync`.

   | Outcome | Meaning |
   |---|---|
   | `Released` | The row is in the outbox again and the relay sends it. The record is resolved |
   | `Unreadable` | The envelope is still damaged, or names another message or tenant. Nothing changed |
   | `AlreadyInOutbox` | The outbox holds a message with this ID, sent or not. Nothing changed. Discard the record if that message replaces it |
   | `NotActive` | The record was already released or discarded |

Log event 107 says that the relay could not park a row because the store failed. The row is still in the outbox and its shard is blocked and backs off. When the store is back, the relay parks the row at its next attempt.

## Alerts to set

- Any increase of `sinew.relay.rows.quarantined`: each one is a message that was not sent.

- `sinew.relay.shards.failing` above 0 for more than a few minutes.
- A rising rate of `sinew.relay.shard.failures`.
- The relay health check, which is unhealthy while a shard is blocked.

## Limits

- With the outbox quarantine off, which is the default, the relay blocks the shard until a person acts.
- With it on, a row that is not provably damaged still blocks: a row a newer build wrote, and a row whose wire profile cannot write it. The steps at the top of this page apply.
- The repair statements run in tests against PostgreSQL 17.6 and SQL Server 2025 (LocalDB). They were not run on another version.
- Other relay failures are different: a broker outage backs the shard off and recovers by itself, and a store outage fails the whole cycle. See [failure behaviour](/guide/operations/failure-behaviour).
