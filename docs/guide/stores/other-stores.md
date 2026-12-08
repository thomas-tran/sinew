---
title: Stores that are not built
description: Message stores and store features that do not exist in version 1, and what to use instead.
type: concept
area: durability
verified: af13b92
---

# Stores that are not built

::: info Status
Not built. Only the in-memory store, the PostgreSQL store and the EF Core store (SQL Server and PostgreSQL) exist. Nothing on this page is a feature.
:::

This page lists stores people ask about so you do not plan around them. A package name is not reserved by being listed here.

## Definition

A message store is the component that commits outbox rows, inbox records and saga state with your business data. See [message stores](/guide/stores/).

## Not built

| Store or feature | State | Use instead |
|---|---|---|
| Cosmos DB | Not built, see [Cosmos DB](/guide/stores/cosmos-db) | PostgreSQL or EF Core |
| DynamoDB | Not built, see [DynamoDB](/guide/stores/dynamodb) | PostgreSQL or EF Core |
| MongoDB, SQLite, MySQL, Spanner, Aurora DSQL | Not built, no decision record | PostgreSQL or EF Core |
| A dedicated ADO.NET SQL Server package | Not built. There is no `Sinew.Store.SqlServer` package | SQL Server through the [EF Core store](/guide/stores/sql-server) |
| Claim check (blob storage for large bodies) | Not built, see [claim check](/guide/durability/claim-check) | Send an identifier |
| CDC relay, row-level security, partitioned tables | Not built | The polling relay and a `tenant` key column |

## Built

| Store | Package | Page |
|---|---|---|
| In-memory | `Sinew.Messaging` | [Store contract](/guide/stores/message-store) |
| PostgreSQL (Npgsql) | `Sinew.Store.PostgreSql` | [PostgreSQL message store](/guide/stores/postgresql-message-store) |
| EF Core, SQL Server and PostgreSQL | `Sinew.Store.EntityFrameworkCore` | [EF Core store](/guide/stores/entity-framework-core) |

## Related

- [Roadmap](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/roadmap.md)
- [Stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md)
