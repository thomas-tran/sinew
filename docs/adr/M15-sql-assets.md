---
title: "M15: Where the SQL lives"
description: Decision to move schema DDL to embedded SQL resources and keep DML in C#.
type: design
area: durability
verified: 9527a57
---

# M15: Where the SQL lives

**Status:** Accepted by the product owner on 2026-12-07; implemented · **Roadmap:** 1.0 hardening · **Scope:** `Sinew.Store.PostgreSql`, `Sinew.Store.EntityFrameworkCore` (PostgreSQL and SQL Server dialects), docs and release assets

## Context

All SQL in `src/` sits in five files: `PostgreSqlSchema.cs`, `PostgreSqlMessageStore.cs` (the `Sql` class), `StoreDialect.cs`, `PostgreSqlDialect.cs` and `SqlServerDialect.cs`. Health checks, retention services, transports and the CLI contain no SQL. There are no `.sql` files and no `EmbeddedResource` items.

Two kinds of SQL live there:

- **DDL.** Three schema scripts, about 650 lines in total. They are the artefact that DBAs and migration pipelines consume. `EfCoreExtensions` tells users to pass `EfCoreSchema.Script` to `migrationBuilder.Sql`. Today a DBA gets the text only by running code, and the text sits in C# raw strings that mix PostgreSQL dollar quoting with double-brace tokens.
- **DML.** About 40 short statements for outbox, inbox, saga, receipt, quarantine and retention work. Each statement is coupled to parameter names and to the order of columns the C# code reads back.

All values are bound parameters. The only interpolated input is the schema name, which is validated by a regular expression and quoted before use. No injection exposure was found.

Nothing has been released (see `CHANGELOG.md`), so the layout can change without a compatibility cost. The review that led to this decision is recorded in the section "Review findings" below.

## Invariants

1. **Every value stays a bound parameter.** The schema name is the only text substituted into SQL, and it is validated before substitution.
2. **A DBA can get the exact script a store runs** without running the application, and that script is the one the tests execute.
3. **No second source of truth at run time.** The script a store runs is loaded from the assembly that runs it. Loose files next to the assembly are never read.
4. **Hot-path statements stay next to the code that binds them.**
5. **After the first release, a schema change is additive and guarded within a major version.** A change that cannot be additive needs a numbered script and a schema version bump.

## Options considered

| Option | Summary | Verdict |
|---|---|---|
| A | Keep everything as C# constants | Cheapest. DBAs still get SQL only through code, and DDL stays in raw strings. Rejected |
| B | A plus committed, rendered golden scripts | Smallest change that fixes DBA reviewability. Valid, but leaves long DDL in C# with no SQL tooling. Not chosen |
| **C** | **DDL as embedded `.sql` resources, DML as constants, committed rendered golden scripts** | **Chosen** |
| D | Everything as embedded files | About 100 files. Statement text, parameter names and reader ordinals would drift apart. Dynamic statements (`MarkSent(count)`, `Release(count)`, `BuildAssign`) cannot be static files. Rejected |
| E | A source generator that emits constants from `.sql` | No run-time loading, but adds a build component for three files. Rejected |

## Decision

1. **DDL moves to embedded `.sql` resources**, one per store and dialect: the Npgsql store, EF Core on PostgreSQL, EF Core on SQL Server. They are loaded with `typeof(X).Assembly.GetManifestResourceStream`, with an explicit `LogicalName` so a folder or namespace rename never renames the resource. `Script()` stays the public entry point and the loader stays internal.
2. **Tokens.** Three tokens, written in double braces, are the only substitutions. Validation runs before substitution. A test fails when any token remains after rendering.

   ```text
   {{schema}}   the validated raw schema name
   {{qschema}}  the quoted schema name
   {{bin}}      T-SQL only
   ```
3. **DML stays in C#** as constants and raw string literals, per dialect. The one-line version stamp, lock and read statements also stay.
4. **Rendered golden scripts are committed** for the default schema name, one per dialect, and a test fails when the rendered output differs from the committed file. Line endings are normalised in the comparison, and `.gitattributes` pins `*.sql` to LF.
5. **Scripts are published as docs and release assets**, generated from the same resources. They are not shipped as NuGet content files, because those are copied into consumer projects only under specific rules, are ignored by single-file and AOT publish, and can diverge from the loaded assembly.
6. **No migration runner is built now.** The rule in invariant 5 is recorded here and in the compatibility page. Embedded resources are the natural carrier for numbered scripts (`V3__initial.sql`, `V4__...`) if a non-additive change is ever needed.
7. **The two PostgreSQL schemas are not unified.** They differ in function: the saga `id` is `uuid` in one and `text` in the other, `recent_message_ids` is `text[]` against JSON text, the trigger bodies differ, and the EF Core store has no receipt or recurring tables.

## Consequences

**Easier**

- DBAs and pipelines get a reviewable script that `psql -f` and `sqlcmd` can validate. Linters and formatters can run in CI on real `.sql`.
- Diffs of schema changes are clean, with comments that read as SQL comments.
- There is a seam for numbered migrations later.

**Harder**

- A token typo is a run-time error, not a compile error. The no-unreplaced-token test and the golden test cover it.
- Three files stay in step by hand, as three raw strings do today.
- The T-SQL `EXEC(...)` ordering in the guarded ALTERs must be preserved textually.
- Reviewers may expect all SQL to leave C# after this. It does not: DML stays, for the reasons in invariant 4.

**Follow-ups, in scope for this ADR**

- Give each store its own `schema_version.component` value (for example `messaging.efcore`), or document and enforce "one store per schema". Today both PostgreSQL stores use the same default schema `sinew`, the same function and trigger name `outbox_assign_sequence` and `component = 'messaging'`, with versions 3 and 1. Pointing both at one schema would let the later `CREATE OR REPLACE FUNCTION` overwrite the other store's trigger body, and the Npgsql store would reject an EF-created database as a pre-release layout. **Done as "one store per schema", enforced** (see "Implementation notes").
- Validate the schema name inside the dialect constructors, not only in their callers. **Done.**
- Add the guarded quarantine ALTERs to the EF scripts, so the pattern matches the Npgsql script before the first release. **Done**, with an upgrade test on both providers.
- Fix `docs/guide/stores/postgresql-message-store.md`, which says schema version 2 where the code is 3. **Done.**
- Rewrite or retire `docs/design/message-store-schema.md`, which describes an earlier partitioned design that does not match the shipped DDL. **Rewritten** to describe the shipped scripts.

## Implementation notes

- The three scripts are `Sql/postgresql-store.sql` (Npgsql store) and `Sql/efcore-postgresql.sql`, `Sql/efcore-sqlserver.sql` (EF Core store). The resource names are `Sinew.Store.PostgreSql.schema.sql`, `Sinew.Store.EntityFrameworkCore.postgresql.schema.sql` and `Sinew.Store.EntityFrameworkCore.sqlserver.schema.sql`. Each package has its own internal `SqlAssets` loader; no shared assembly was added for it.
- The loader validates the schema name, replaces the three tokens of the Decision section, normalises CRLF to LF, and throws if any opening double brace remains in the output.
- The move was checked for equivalence: the rendered text for two schema names matched the text the C# raw strings produced before the move, apart from one trailing newline.
- Goldens are in `scripts/sql`. A test rewrites them when `SINEW_UPDATE_SQL=1` is set. The release workflow attaches them to the GitHub release.
- **One store per schema, enforced.** The follow-up allowed either distinct `component` values or a documented rule. Distinct version components would have changed the `messaging` row that `SchemaTests`, `PostgreSqlStoreTests`, `PostgreSqlOutboxOrderTests` and `PostgreSqlSchemaUpgradeTests` read and write, and the brief for this change kept those tests unchanged. Instead each store stamps an owner row next to the `messaging` version row (`store.npgsql` or `store.efcore`) and, in the same transaction, refuses a schema that holds the other's owner row. The check runs before the version check, so the refusal names the real cause, and the uncommitted transaction leaves the other store's trigger function as it was. A database created before the owner rows existed gets its row on the next start. The `messaging` version row and the Npgsql "pre-release layout" guard are unchanged.
- The EF Core scripts gained the guarded ALTERs for `quarantine.resolved_by` and `quarantine.resolution_note`.

## Verification

- **AOT gate: passed.** `dotnet publish samples/MessagingAot -c Release -o artifacts/aot-messaging` (the CI command) on 2026-12-08, SDK 11.0.100 with the `net10.0` target, Windows x64, ILCompiler 10.0.15: exit code 0 and no warning lines (no `IL2xxx` or `IL3xxx`). The first attempt failed at the link step because `vswhere.exe` was not on `PATH` (a machine setting, after native code generation had finished); adding the Visual Studio Installer folder to `PATH` fixed it, with no change to the repository. The published executable then passed all its checks without services, and with PostgreSQL 17.6 from the CI image digest, where `PostgreSqlSchema.EnsureAsync` loaded the embedded script in native code and the store ran end to end. Not run: Linux, and the trimmed non-AOT publish.
- `SchemaTests` and `PostgreSqlSchemaUpgradeTests` run unchanged and stay green.
- New tests: golden render per dialect, no unreplaced tokens, resource present in the assembly and in the packed assembly (`PackageContentTests`), dialect constructor validation, guarded quarantine ALTERs, owner rows and the refusal of the other store's schema, and the quarantine column upgrade on PostgreSQL and SQL Server.

## Risks accepted and how each is mitigated

| Risk | Mitigation and why it is enough | Residual |
|---|---|---|
| Resource lookup is not AOT-safe in practice | The AOT publish of the sample is a merge gate, and a failed check stops the work | None: the gate passed (see Verification) |
| The rendered script differs from what runs | The golden test renders through the same loader the stores use | Scripts for a non-default schema name are rendered, not committed |
| A script and the model drift apart | The existing test that reads every column of the model against the DDL keeps running | A column used only in DML that no test reads |
| Line endings change the executed text | `.gitattributes` pins LF and the golden test normalises endings | None intended |
| Public API grows by accident | The loader is internal, and package validation runs in CI | None |

## Revisit when

The first schema change that cannot be additive. At that point decide whether to build a runner for numbered scripts.

## Review findings

Source: a read-only review of 2026-12-07. Findings with confidence and severity:

| # | Finding | Confidence | Severity |
|---|---|---|---|
| 1 | Both PostgreSQL stores share function and trigger name and `component = 'messaging'` with different versions | Medium | Low |
| 2 | The PostgreSQL store guide states schema version 2; the code is 3 | High | Low |
| 3 | `docs/design/message-store-schema.md` does not match the shipped DDL | High | Low |
| 4 | Dialect constructors interpolate the schema name and rely on callers to validate it | High | Low |
| 5 | The EF scripts lack the quarantine guarded ALTERs the Npgsql script has | High | Low (pre-release) |
| 6 | No injection exposure: all values are parameters, the schema name is validated | High | Info |
| 7 | AOT safety of resource loading is expected, not verified | Medium | Low |
