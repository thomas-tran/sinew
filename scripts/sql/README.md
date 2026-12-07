# Schema scripts

The DDL the message stores run, rendered for the default schema name `sinew`. Review them, or apply them with `psql -f` or `sqlcmd -i`. Every script is idempotent.

| File | Store |
|---|---|
| `postgresql-store.sql` | `Sinew.Store.PostgreSql` |
| `efcore-postgresql.sql` | `Sinew.Store.EntityFrameworkCore` on PostgreSQL |
| `efcore-sqlserver.sql` | `Sinew.Store.EntityFrameworkCore` on SQL Server |

Do not edit these files by hand. The source of each is an embedded resource under `src/Stores/*/Sql`, and a test fails when the rendered script differs from the file here. After an intended change, run the store tests once with `SINEW_UPDATE_SQL=1` and review the diff. The scripts do not record the schema version; the stores do (see `docs/design/message-store-schema.md`). For another schema name, call `PostgreSqlSchema.Script(schema)` or `EfCoreSchema.Script(provider, schema)`.
