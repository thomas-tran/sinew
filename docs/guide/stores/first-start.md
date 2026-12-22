---
title: Create the database and tables
description: Create the database and the Sinew tables on first start, with several instances, and move that work to a deployment step in production.
type: guide
area: durability
verified: 33cd9fd
---

# Create the database and tables

::: info Status
Built from what the stores already offer; there is no migration runner. Tested on .NET 10 and .NET 11. Verified against: PostgreSQL 17.6 in Docker (both stores) and SQL Server 2022 on LocalDB (EF Core store). Not verified: Azure SQL, managed PostgreSQL, a restricted login on SQL Server. Decision record: [ADR M15](/adr/M15-sql-assets).
:::

`AddSinewMessaging` does not create a database or a table. This page has a recipe for each store: create the database if it is missing, then the tables, and do it safely when several instances start at once. In development the service runs the recipe at start. In production a deployment step runs it, with an identity of its own.

## Prerequisites

- The [PostgreSQL store](/guide/stores/postgresql-message-store) or the [EF Core store](/guide/stores/entity-framework-core), registered.
- For the recipe, an identity that may create the database (`CREATEDB` on PostgreSQL, `CREATE ANY DATABASE` on SQL Server) and the tables. The service itself needs less; see [run it from a deployment step](#run-it-from-a-deployment-step-in-production).

## PostgreSQL store

The code is in `samples/OutboxShop`.

1. Create the database. The check and the `CREATE DATABASE` are two steps, so two instances can both find it missing. The one that loses gets an error, which the code ignores:

   <<< @/../samples/OutboxShop/FirstStart.cs#create-database{csharp}

2. Create the tables. `PostgreSqlSchema.EnsureAsync` takes an advisory lock, creates what is missing and records the schema version. Your own tables need a lock too:

   <<< @/../samples/OutboxShop/ShopDatabase.cs#ensure-tables{csharp}

3. Run both before the host starts, in development or when the program is started with `--migrate`:

   <<< @/../samples/OutboxShop/FirstStart.cs#run-service{csharp}

If your infrastructure code creates the database, leave step 1 out.

## EF Core store

The code is in `samples/EfCoreShop` and is the same for SQL Server and PostgreSQL.

1. Create a migration for your own tables with `dotnet ef migrations add`. The Sinew tables are not in it, because the model excludes them ([create the tables](/guide/stores/entity-framework-core#create-the-tables)).
2. Create the database, apply the migrations and create the Sinew tables:

   <<< @/../samples/EfCoreShop/ShopDb.cs#create-schema{csharp}

3. Call it before the host starts, behind the same switch as in step 3 above. Resolve the context from a scope.

Do not use `EnsureCreated`. It does nothing when the database already has a table, and it leaves out the trigger, the sequence and the indexes of the Sinew tables.

## Several instances at once

| Step | What makes it safe |
|---|---|
| Create the database | Nothing locks it. The recipe accepts that another instance was first |
| `PostgreSqlSchema.EnsureAsync`, `EfCoreSchema.EnsureAsync` | A lock in the database for the length of the script. The others wait, then find everything in place |
| `Database.MigrateAsync` | The migration lock of EF Core 9 and later |
| Your own DDL on PostgreSQL | The advisory lock in the recipe. Without it, two instances that run `CREATE TABLE IF NOT EXISTS` at once can fail with `23505` |

Tests start four instances at once on a server without the database, several times, for each store and provider.

## What is checked at start

Nothing checks the tables when the host starts, and the stores have no option for it. `VerifyOnStartup`, which is on by default, belongs to the [Key Vault key provider](/guide/security/key-vault): it unwraps the current key and does not look at the database.

A service without its tables starts. Each relay cycle fails and is logged, `PublishAsync` throws, and `OutboxRelayHealthCheck` is unhealthy. `MessageStoreHealthCheck` stays healthy, because it only opens a transaction. When the tables exist, the relay recovers without a restart. Put `OutboxRelayHealthCheck` in the readiness probe, so an instance that was deployed before its tables gets no traffic.

Only `EnsureAsync` compares the schema version with the package and refuses a newer one. A service that does not call it does not make that check.

## Run it from a deployment step in production

Run the same program with `--migrate` and the connection string of a migration identity, wait for it to succeed, and then start the instances without the switch. The reasons:

- **Least privilege.** An identity that can create tables can also drop them and disable the trigger that orders the outbox. The service needs neither, and a flaw in the service then cannot do it.
- **One failure in one place.** A script that fails stops the deployment. At start it stops every new instance, again and again.
- **Review.** The scripts can be read before they run. `PostgreSqlSchema.Script` and `EfCoreSchema.Script` return them for your schema name, and `scripts/sql/` in the repository has them for the default name.
- **Locks.** A change to a large table can hold a lock for a long time. You choose when that happens.

The migration identity then grants the service what it needs. On PostgreSQL:

<<< @/../samples/OutboxShop/FirstStart.cs#grant-runtime-role{csharp}

A test runs the sample with a role that has only these rights, and checks that `EnsureAsync` is refused for it. Run the grants again after an upgrade that adds a table. The rights for SQL Server are under [database permissions](/guide/stores/entity-framework-core#database-permissions).

A pipeline that applies plain SQL can run the scripts instead of the program. They are idempotent, but they do not record the schema version. For EF Core you can put the script [inside a migration](/guide/stores/entity-framework-core#create-the-tables), and `dotnet ef migrations bundle` then applies it with your own tables. An applied migration does not run again, so add a new one with the script when a release changes it.

## Expected result

The first run creates the database, your tables and the schema with the Sinew tables. A second run changes nothing and keeps the data. `schema_version` has a row for the version.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `permission denied to create database`, or error 262 on SQL Server | The identity may not create a database | Create it with your infrastructure code, or use the migration identity |
| `42501` from `EnsureAsync` | The service's own role runs it | Run it from the deployment step only |
| `42P01` from the relay | The tables do not exist, or `Schema` names another schema | Run the recipe; compare the schema names |
| `There is already an object named ...` from a migration | The tables were created earlier without a migration, for example by `EnsureCreated` | Start with an empty database, or mark the migration as applied |

## Next steps

- [Consumer host](/guide/messaging/consumer-host) and its health checks
- [Message store schema](/design/message-store-schema)
- [Retention](/guide/messaging/retention)
