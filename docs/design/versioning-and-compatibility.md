---
title: Versioning and compatibility design
description: "Design of versioning in Sinew: the built target frameworks, public API files, envelope format version and store schema version, and the upcasters, schema migration and deprecation parts that are not built."
type: design
area: operations
verified: 5457b84
---

# Versioning and compatibility design

::: info Status
Built: the target frameworks `net10.0` and `net11.0` with one public API and `netstandard2.0` for `Sinew.Abstractions`, `PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt` files with the analyzer, package validation with a baseline version, the envelope format version (`EnvelopeFormat.Version` 1 for plaintext, `EncryptedVersion` 2, a build reads versions 1 to 2 and refuses others), the encryption scheme version (`PayloadEncryption.CurrentVersion` 2, a build reads 1 and 2), and an integer store schema version (PostgreSQL 3, EF Core 1) that a build refuses to start against when the database version is newer than it supports. Tested on .NET 10 and .NET 11. Verified against: unit tests and PostgreSQL 17.6. Not built: upcasters (`IUpcaster`), `Envelope:WriteVersion`, the per-component schema version window, `Store:AutoMigrate` and `Store:SchemaCheck`, expand-migrate-contract tooling and `store script`, `SNW91xx` deprecation IDs, per-target public API folders and the cross-target API comparison, the mixed-package-version warning, the version and contract metrics, and the wire and schema compatibility suites against a previous release. Those parts are design intent. Decision records: [ADR M8](/adr/M8-string-identity-and-wire-profiles), [ADR P1](/adr/P1-public-api-shape-rules-for-1-0).
:::

Sinew versions several things independently: packages, target frameworks, the public API per framework, the wire envelope, the store schema and each message contract. Each has its own rules, so a service can upgrade packages without draining queues, move from .NET 10 to .NET 11 without code changes, and evolve a message contract while producers and consumers deploy on their own schedules. This page defines those rules and the mechanisms that enforce them. The user-facing summary is in [target frameworks](/introduction/target-frameworks).

## Responsibilities

- Define semantic versioning for packages and what counts as a breaking change.
- Define the target framework policy and keep one public API across targets.
- Version the envelope and store schema separately from packages, and guarantee that every release reads the previous major version's messages.
- Make store schema changes without downtime.
- Define how message contracts evolve and how deprecation is announced.

## Non-goals

- Versioning of business APIs (HTTP endpoints) beyond what the manifest records. ASP.NET Core API versioning applies to endpoints as usual.
- Long-term support for targets after Microsoft ends support.

## Context

The NFR "every release reads the previous major version's messages; rolling upgrades without draining queues" ([design overview](/design/)) drives most of this page. The [manifest](/design/manifest) enforces contract compatibility; the [message store schema](/design/message-store-schema) defines the tables whose evolution is described here; the [envelope](/design/envelope-and-codecs) carries its own version.

## What is built

| Axis | What exists | Where |
|---|---|---|
| Packages | One version for the `Sinew.*` packages, taken from the git tag (MinVer). Package validation against a baseline version (`SinewApiBaselineVersion`) | `build/Packaging.props` |
| Target frameworks | `net10.0` and `net11.0` for runtime packages, plus `netstandard2.0` for `Sinew.Abstractions`. `net11.0` is built only when the .NET 11 SDK is installed. `Sinew.Tool` targets `net10.0` only | the `.csproj` files and `Directory.Build.props`; [supported .NET versions](/introduction/target-frameworks) |
| Public API | One pair of `PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt` files per package, checked by the analyzer on every target of the package | each `src` project; [ADR P1](/adr/P1-public-api-shape-rules-for-1-0) |
| Envelope | An integer format version in the envelope: 1 for plaintext, 2 for an encrypted payload. A build writes version 1 or 2 and reads 1 to 2; an encrypted message is refused by a reader that predates encryption | `EnvelopeFormat` |
| Encryption scheme | An integer scheme version in the envelope's encryption block (`PayloadEncryption.Version`). A build writes 2 and reads 1 and 2. Version 1 binds the key ID, algorithm, scheme version, message ID, contract name and version, and tenant into the AES-GCM associated data. Version 2 also binds the expiry (`expiresat`), so a writer to the broker cannot change or remove it. A reader that only knows version 1 refuses a version 2 message, so upgrade receivers before senders | `PayloadEncryption`, `PayloadAad` |
| Store schema | An integer schema version stamped in the `messaging` row of `schema_version` (PostgreSQL store 3, EF Core stores 1). A build that finds a newer version than it supports fails to start with a message. The PostgreSQL store also refuses a version below 3, which no release used | `PostgreSqlSchema`, `EfCoreSchema`; [message store schema](/design/message-store-schema#versions-and-upgrades) |
| Message contracts | `[Message(name, Version = n)]`; a contract version is part of the registered wire name and version | [Messages](/guide/messages) |

A message contract change that is not compatible is made by registering a new version next to the old one. A reader that has not registered a version rejects the message as `UnknownContract`. Upcasting an old version to a new one is not built.

## Design: version axes, rules and process

::: warning Not built
The sections below are the design. Where they differ from "What is built" above, the built section and the code are right. The envelope version is an integer format version, not `sinewenvversion` 1.1; there is no upcaster, no `Sinew:Envelope:*` or `Sinew:Store:*` key, no `sinew.info`, `sinew.envelope.received` or `sinew.contract.*` metric, and no previous-release test suites yet. The support periods are proposals.
:::

### Data structures: version axes

| Axis | Identifier | Where it is recorded | Changes when |
|---|---|---|---|
| Packages | SemVer `MAJOR.MINOR.PATCH`, one version for every `Sinew.*` package | NuGet | Every release |
| Target frameworks | `net10.0`, `net11.0`; `netstandard2.0` for Abstractions | Package | A .NET version ships or leaves support |
| Public API | `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt` per target | Source repository | Any public surface change |
| Envelope | `sinewenvversion` extension (an integer in the built format); version byte in the compact header (not built) | Every message | A change to envelope semantics |
| Store schema | Integer version per component (`core`, `outbox`, `inbox`, `receipts`, `sagas`, `scheduling`, `quarantine`) | `sinew.schema_version` | A DDL change |
| Message contracts | `[Message("name", Version = n)]` | Envelope `dataschema`; manifest | A breaking contract change |
| Manifest format | `manifestVersion` | Manifest | A format change |
| Generator | Generator version; Roslyn baseline | Manifest; `[GeneratedCode]` | Every release; Roslyn baseline only in a major |

All packages ship in lockstep with one version number. Mixing versions in one host is not tested. `sinew environment check <target>` fails for a build output with a mixed set. A build warning for it is design and is not built.

### Algorithms

#### Package semantic versioning

| Change | Version part |
|---|---|
| Removing or changing a public member, changing behaviour a caller can reasonably depend on, dropping a target framework, dropping read support for an envelope major or a store schema version | Major |
| New features, new public members, a new target framework, new analyzers at Info or Warning severity, a new envelope minor version that old readers ignore | Minor |
| Bug fixes, performance work, documentation | Patch |

A new analyzer that reports an **error** for code that used to compile is treated as breaking and ships only in a major release, unless it detects code that was already incorrect at runtime (for example a missing handler); those ship in a minor release with a code fix.

**Support:** the latest minor of the current major receives fixes. The previous major receives security fixes for 12 months after the next major ships, or until Microsoft ends support for all of its targets, whichever comes first.

#### Target framework policy

| .NET | Microsoft support | Sinew |
|---|---|---|
| .NET 10 (LTS) | Until November 2028 | 1.x targets `net10.0` |
| .NET 11 (STS) | Until November 2028 | 1.x targets `net11.0` |
| .NET 12 (LTS) | From its release | Added to 1.x in a minor release |
| Any target past its end of support | — | Removed only in the next major release |

Rules:
1. **One public API.** The public surface is identical on `net10.0` and `net11.0` (and later `net12.0`). Target-specific code (`#if NET11_0_OR_GREATER`) is allowed only in internal code paths.
2. **Dependencies per target.** `Microsoft.Extensions.*` 10.x on `net10.0`, 11.x on `net11.0`, chosen per target in the package.
3. **`netstandard2.0` is the contracts package only.** `Sinew.Abstractions` builds for `netstandard2.0` with the same source and the same public API as the other targets: the message interfaces, the message attributes, the handler interfaces, `IDispatcher` and the caller types. It references `Microsoft.Bcl.AsyncInterfaces` and `System.Threading.Tasks.Extensions` on that target for `IAsyncEnumerable<T>` and `ValueTask`. The `Sinew` package, which holds the dispatcher, behaviors and generator, has no `netstandard2.0` target.
4. **.NET 11 improvements stay internal.** Examples: runtime-async benefits to `ExecutionContext` capture, System.Text.Json closed-hierarchy support. Neither changes the public API or the wire format.
5. **Wire format is target-independent.** A `net10.0` producer and a `net11.0` consumer exchange every contract; a cross-target serialization test enforces it ([source generator](/design/source-generator)).
6. **SDK and Roslyn.** The generator is built against the Roslyn shipped with the .NET 10 SDK, so it loads in the .NET 10, 11 and 12 SDKs. The Roslyn baseline moves only in a major release that drops .NET 10 SDK support.

#### Public API enforcement per target

Built: one pair of API files per package, which the analyzer checks on every target of the package. Not built: the per-target folders and the CI comparison below.

- `Microsoft.CodeAnalysis.PublicApiAnalyzers` runs with separate files per target (`PublicAPI/net10.0/`, `PublicAPI/net11.0/`, `PublicAPI/netstandard2.0/` for Abstractions). Any unrecorded public change fails the build.
- A CI step compares the `net10.0` and `net11.0` files and fails if they differ. For Abstractions it checks that the `netstandard2.0` file is a subset of the `net10.0` file.
- SDK package validation (`EnablePackageValidation`, with `PackageValidationBaselineVersion` set to the last released version) checks binary compatibility against the previous release and between targets inside the package. In a minor or patch release, any reported break fails the build. Built: the baseline is `1.0.0-rc.1.3` today.
- Generated-code support types (`Sinew.Infrastructure`, `[EditorBrowsable(Never)]`) are public because generated code in consumer assemblies calls them. They follow the same rules, with one addition: code generated by version N must keep compiling and running against core version N and later within the same major, because packages restore independently of a rebuild.

#### Wire envelope versioning

The envelope version has a major and a minor part (`sinewenvversion` = `1` means 1.0; `1.1` a minor).

| Change | Version effect | Reader behaviour |
|---|---|---|
| New optional extension | Minor | Older readers ignore unknown extensions (CloudEvents rule) |
| New meaning for an existing field, a field that readers must understand, a new compact header layout | Major | Readers accept their own major and the previous one |

**Guarantee:** every release reads envelopes of its own major and the previous major. Removing read support for a major is itself a major package release.

**Two-phase rollout of a new envelope major:**
1. Release N adds read support for envelope major `E+1`, while writers keep writing `E` (`Envelope:WriteVersion` defaults to `E`).
2. When every service in the flow runs release N or later, release N+1 changes the default write version to `E+1`. Operators can switch earlier per service by setting `Envelope:WriteVersion`.
3. Read support for `E` is removed no earlier than the next package major after release N+1.

Messages already in outboxes, quarantine, scheduled tables, parked tables and broker retention keep their original envelope version. Replay and redrive send them unchanged, which is why read support must outlive the longest retention.

#### Store schema versioning and zero-downtime migration

Store schema versions are independent per component and independent of package versions. The rule is **expand, migrate, contract**:

| Step | Release | Schema change | Code |
|---|---|---|---|
| Expand | N | Add only: new tables, nullable columns or columns with constant defaults, new indexes built online | Code N works with the expanded schema; code N−1 keeps working against it |
| Migrate | N | Backfill in batches if needed, by a lease-held background task | Code N writes both old and new shapes when a shape changes |
| Contract | N+1 or later | Drop old columns, tables or indexes | Code N+1 no longer reads or writes the old shape |

Rules:
- A release never renames, drops or narrows a column it adds or reads in the same release.
- Indexes are created with `CREATE INDEX CONCURRENTLY` on PostgreSQL. On SQL Server `ONLINE = ON` is used where the edition supports it; on editions without online index builds, the script is marked as needing a maintenance window and `store script` says so.
- `ALTER TABLE ... ADD COLUMN` with a constant default is a metadata-only change on PostgreSQL 11+ and on SQL Server for nullable columns or constant defaults (edition-dependent for `NOT NULL`); scripts choose the metadata-only form.
- Locks on hot tables are taken with `lock_timeout` (PostgreSQL) or `WAIT_AT_LOW_PRIORITY` (SQL Server) and retried, so a migration never queues behind a long transaction and blocks the request path.
- Changing partitioning cannot be done in place. Example: changing `Dedupe:RetentionDays` changes the inbox ring size. Release N creates `sinew.inbox_v2` with the new ring; consumers insert into `inbox_v2` and check both tables for duplicates; after the old retention has passed, release N+1 stops reading `sinew.inbox` and drops it.

**Version window at startup.** Each package release declares, per component, the minimum and maximum schema versions it supports. The host reads `sinew.schema_version` and:
- refuses to start if the schema is older than the minimum (migrations have not run);
- runs normally if the schema is newer but within the maximum (a newer release expanded it);
- refuses to start if the schema is beyond the maximum (a contract step removed something this release needs).

This is what lets instances of releases N−1 and N run side by side during a rolling upgrade.

#### Message contract evolution

The compatibility rules are defined in the [manifest](/design/manifest#not-built-schema-compatibility-rules) and summarised in [messages](/guide/messages). The process for a breaking change:

1. **Keep the old record** with its version (`[Message("orders.order-placed", Version = 1)]`, renamed `OrderPlacedV1`), add the new record with `Version = 2`, and add an upcaster `IUpcaster<OrderPlacedV1, OrderPlaced>`. The generator chains upcasters (v1 to v2 to v3) and routes every older version to the latest handler.
2. **Deploy readers first.** Every consumer of the contract ships with both versions in its allowlist. The manifest diff reports `NewVersion`.
3. **Deploy the producer.** It now emits v2. If it is deployed first by mistake, readers quarantine v2 as `UnknownContract`; deploy the readers, then replay ([quarantine](/guide/durability/quarantine)).
4. **Retire v1** only when no v1 message can still arrive: past the longest of broker retention (or replay horizon), dedupe retention, quarantine retention, and the age of the oldest scheduled or parked v1 message. `dotnet sinew quarantine list` and the store's scheduled and parked tables show whether any remain.
5. **Mark deprecated** in between with `[Obsolete]` on the old record. The manifest records `deprecated: true`, and an analyzer warning tells any producer that still publishes it.

Invariants:
- A (name, version) pair always means the same schema, within the compatibility mode.
- A message is never rewritten in flight: upcasting happens on the reader, after the allowlist and before the handler, and the stored and transmitted bytes stay those the producer wrote.
- A reader never resolves a type that is not in its allowlist, whatever version arrives.

#### Deprecation policy

| Item | Announced | Removed |
|---|---|---|
| Public API member | `[Obsolete(DiagnosticId = "SNW91xx", UrlFormat = "...")]` in a minor release of major N | In major N+1 at the earliest |
| Configuration key | Old key still read; a startup warning names the new key | In major N+1 at the earliest |
| Envelope major | Release notes and a startup warning when old-major messages are received | Next major after the two-phase rollout completes |
| Store schema object | Contract step scheduled; `store script` lists it | After every supported release has stopped using it |
| Target framework | Release notes when Microsoft announces end of support | First major after end of support |
| Message contract version | `[Obsolete]` on the old record; manifest `deprecated` | When the retirement conditions above hold |

`DiagnosticId` on `ObsoleteAttribute` is not available on `netstandard2.0`, so deprecations in the `netstandard2.0` build of Abstractions use plain `[Obsolete]` messages with the same text. Deprecation IDs use the `SNW91xx` range so they never collide with analyzer rule IDs.

### Concurrency and failure analysis

| Situation | Detection | Behaviour | Invariant kept |
|---|---|---|---|
| Rolling upgrade: N−1 and N instances share a database | Schema version window | Both run; N−1 ignores columns it does not know | No downtime; no lost writes |
| N−1 consumer receives an envelope written by N | Envelope version | Read (same major, unknown extensions ignored) | Previous release reads current messages |
| Producer emits a contract version unknown to a consumer | Allowlist miss | Quarantine `UnknownContract`; replay after readers deploy | Late, not lost |
| Migration blocked by a long transaction | Lock timeout | Step retried; request path not blocked | Migration never causes an outage |
| Contract step run before all instances upgraded | Startup window check on old instances | Old instances refuse to start; running ones fail loudly on missing objects | Contract steps are visible failures, not corruption |
| Generated code from an older generator with a newer core | Package validation and compatibility tests | Works within the major | Rebuild not required for a minor upgrade |
| Mixed package versions in one host | Build warning | Unsupported combination flagged | One tested version per host |

### Performance considerations

- Multi-targeting adds roughly 10% to the framework's build, test and release effort; it adds nothing at runtime for consumers, who load one target.
- Dual reads during a partitioning change (for example two inbox tables) cost one extra index probe per message for the transition period only.
- Upcasting runs once per message on the reader and allocates the new object; producers pay nothing.

### Configuration

| Key (`Sinew:`) | Default | Meaning |
|---|---|---|
| `Envelope:WriteVersion` | The current major's baseline version | Envelope version written by this service |
| `Store:AutoMigrate` | `false` (`true` in `Development`) | Apply store migrations at startup |
| `Store:SchemaCheck` | `Enforce` | `Enforce` or `Warn` for the startup schema window check |

### Observability

| Signal | Type | Tags |
|---|---|---|
| `sinew.info` | Gauge (value 1) | `version`, `target_framework`, `envelope_write_version` |
| `sinew.store.schema_version` | Gauge | `component` |
| `sinew.envelope.received` | Counter | `envelope_version`, `transport` |
| `sinew.contract.received` | Counter | `contract`, `version`, `upcast` (`true`, `false`) |
| `sinew.contract.deprecated_published` | Counter | `contract`, `version` |

`sinew.envelope.received` and `sinew.contract.received` by version show when an old envelope major or contract version has stopped arriving, which is the evidence needed before removing read support.

### Testing

- **CI matrix (built):** pull requests build and test `net10.0` and `net11.0`, publish the samples with Native AOT and run a trimmed publish of the messaging sample (`.github/workflows/ci.yml`).
- **API compatibility (partly built):** the public API files and package validation against the baseline version are built. The per-target files and the cross-target comparison are not.

Not built, design only:

- **Wire compatibility suite:** producers and consumers from the previous release (pinned packages, run as containers) exchange messages with the current release in both directions, for every transport in the conformance kit.
- **Schema compatibility suite:** code from the previous release runs against the current schema; current code runs against the previous schema plus the current expand step.
- **Upgrade under load:** a rolling upgrade from N−1 to N with traffic running, asserting no lost or duplicated effects.
- **Contract evolution:** for every schema rule in the manifest table, serialize with the old type and deserialize with the new, and the reverse, on both targets.

### Open questions

- The support period for the previous major (12 months proposed) depends on the platform team's capacity.
- Whether contract retirement should be checked automatically by querying brokers' retention settings.

### Related

- [Supported .NET versions](/introduction/target-frameworks)
- [Messages and versions](/guide/messages)
- [Manifest design](/design/manifest)
- [Message store schema](/design/message-store-schema)
- [Envelope and codecs](/design/envelope-and-codecs)
- [Packages](/reference/packages)
