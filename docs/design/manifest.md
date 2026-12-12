---
title: Manifest design
description: "Design of the route manifest and the sinew tool: the built route subset and manifest check, and the bindings, contracts, schema diff and startup check that are not built."
type: design
area: security
verified: 5457b84
---

# Manifest design

::: info Status
Built: the route subset of the design (route ID, kind, access level, caller kinds, policy, validation and resource-authorizer flags, pipeline stage names), canonical JSON with `manifestVersion` 1, the `sinew manifest`, `sinew manifest check` and `sinew explain` commands, and `IRouteManifest`, which a running host resolves from DI to list its routes or write the same JSON with `ToJson()`. The tool reads `[assembly: SinewRoute]` attributes with `System.Reflection.Metadata` instead of loading the host, from each target and from the assemblies it references in its output folder. `manifest check` fails on any difference by default (`--fail-on` takes `widening`, `narrowing`, `changed` or `any`), with its own rule set (A1, A2, A4, A5, A10, A11 and R1) for the route subset. Tested on .NET 10 and .NET 11. Verified against: the tool and generator tests. Not built: bindings, contracts and schemas, topics, system elevations, configuration merge, the startup check and `Manifest:Enforce`, SNW0103 and SNW0104, a `diff` command, `topology`, `--format`, and JSON Schema publication. Sections for those parts are marked below and are the design record, not verified against the code.
:::

The manifest is the reviewable record of what a service exposes. The design covers every route with its access level, caller kinds, bindings and pipeline, every wire contract with its schema, ordering and delivery settings, every topic pattern and every elevation to `System`. Only the routes are built: the generator embeds one `SinewRoute` attribute per route, the CLI reads them and CI diffs them against a committed baseline. Merging configuration, contracts and bindings, and the startup check, are design. This page defines the format, the merge, the diff algorithm with its classification rules, and the CI integration. The user-facing view is in [manifest and CI gate](/guide/security/manifest).

## Responsibilities

Built: the canonical format (without a published JSON Schema) and the route diff. The rest is design.

- Define a canonical, deterministic JSON format with a published JSON Schema.
- Merge module fragments, compile-time bindings and configuration-based transport routes into one manifest per host.
- Classify every difference between two manifests as widening, narrowing, breaking, compatible, review or informational.
- Decide schema compatibility for System.Text.Json contracts without running user code.
- Let the host refuse to start when its runtime bindings are not in the manifest.

## Non-goals

- Authorization at runtime. The dispatcher enforces access; the manifest only records it.
- Cross-repository contract registry. The diff compares two files; a central registry that checks every consumer of a contract is an open question.
- Describing business behaviour. A manifest says who can call what, not what the handler does.

## Context

The developer workflow diagram on the [source generator](/design/source-generator) page shows where the manifest gate sits: the build emits the route attributes and CI compares them with the committed file. The manifest connects three phases: the [source generator](/design/source-generator) writes fragments, the `Sinew.Tool` CLI (built: `sinew manifest`, `sinew manifest check` and `sinew explain`; not built: `diff` and `topology`) consumes them in CI, and the host's startup check (not built) reads the embedded fragment. Analyzers SNW0103 (access widened) and SNW0104 (breaking schema change), also not built, would run the same diff logic in the IDE.

## Data structures

### Not built: Top level

::: warning Not built
The built manifest has only `$schema`, `manifestVersion` and `routes`. A route has `id`, `kind` (`command`, `query`, `event` or `stream`), `access` (`level` is `internal` or `protected`; `policy` only when set; `callers` sorted by name), the booleans `validation` and `resourceAuthorizer`, and `pipeline`. In the design below `resourceAuthorizer` is a type name and `level` can also be `workload`; the built fields are the simpler ones. `service`, `assemblyVersion`, `generator`, `serializer`, `contracts`, `topics` and `systemElevations` below are design intent. The rest of this section applies to the route subset only.
:::

```json
{
  "$schema": "urn:sinew:manifest:1",
  "manifestVersion": 1,
  "service": "orders",
  "assemblyVersion": "1.8.0",
  "generator": { "version": "1.0.0" },
  "serializer": { "naming": "camelCase", "enums": "string", "nulls": "omit", "unmapped": "skip", "respectNullable": true, "respectRequiredConstructorParameters": true },
  "routes": [],
  "contracts": [],
  "topics": { "templates": [], "allowed": [] },
  "systemElevations": []
}
```

The format is canonical: object keys and arrays are sorted (routes by `id`, contracts by `name` then `version`, bindings by type then identity), numbers and strings are written in one form, and there are no timestamps or machine paths. The same source and configuration always produce byte-identical files, which is what makes the "stale manifest" check meaningful.

### Not built: JSON Schema

::: warning Not built
The published JSON Schema is design intent. It is not built and was not verified against the code. The built tool is described in the status banner at the top of the page.
:::

```json
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "urn:sinew:manifest:1",
  "type": "object",
  "required": ["manifestVersion", "service", "routes", "contracts", "topics"],
  "properties": {
    "manifestVersion": { "const": 1 },
    "service": { "type": "string" },
    "assemblyVersion": { "type": "string" },
    "generator": { "type": "object", "properties": { "version": { "type": "string" } } },
    "serializer": { "type": "object" },
    "routes": { "type": "array", "items": { "$ref": "#/$defs/route" } },
    "contracts": { "type": "array", "items": { "$ref": "#/$defs/contract" } },
    "topics": {
      "type": "object",
      "properties": {
        "templates": { "type": "array", "items": { "type": "object", "required": ["contract", "template"],
                       "properties": { "contract": { "type": "string" }, "template": { "type": "string" } } } },
        "allowed":   { "type": "array", "items": { "type": "string" } }
      }
    },
    "systemElevations": { "type": "array", "items": { "type": "object", "required": ["from", "to"],
      "properties": { "from": { "type": "string" }, "to": { "type": "string" }, "reason": { "type": ["string", "null"] }, "dynamic": { "type": "boolean" } } } }
  },
  "$defs": {
    "route": {
      "type": "object",
      "required": ["id", "kind", "access", "pipeline"],
      "properties": {
        "id": { "type": "string" },
        "kind": { "enum": ["command", "query", "event", "stream", "batch", "saga", "remote-command", "integration-event"] },
        "message": { "type": "string" },
        "result": { "type": ["string", "null"] },
        "handler": { "type": ["string", "null"] },
        "access": { "$ref": "#/$defs/access" },
        "resourceAuthorizer": { "type": ["string", "null"] },
        "bindings": { "type": "array", "items": { "$ref": "#/$defs/binding" } },
        "delivery": { "enum": ["Local", "Durable", "BestEffort"] },
        "transactional": { "type": "boolean" },
        "idempotent": { "type": ["object", "null"], "properties": { "window": { "type": "string" } } },
        "dedupe": { "type": ["object", "null"], "properties": { "strategy": { "enum": ["Inbox", "OffsetCheckpoint", "HandlerIsIdempotent"] }, "key": { "type": ["string", "null"] } } },
        "admission": { "type": ["object", "null"], "properties": { "priority": { "enum": ["Critical", "High", "Normal", "BestEffort"] }, "rateLimit": { "type": ["string", "null"] } } },
        "timeoutSeconds": { "type": ["integer", "null"] },
        "ordering": { "$ref": "#/$defs/ordering" },
        "localQueue": { "type": ["object", "null"] },
        "publishStrategy": { "enum": ["Sequential", "Parallel", "Custom", null] },
        "pipeline": { "type": "array", "items": { "type": "string" } },
        "publishes": { "type": "array", "items": { "type": "string" } },
        "sends": { "type": "array", "items": { "type": "string" } },
        "notes": { "type": "array", "items": { "type": "string" } }
      }
    },
    "access": {
      "type": "object",
      "required": ["level", "callers"],
      "properties": {
        "level": { "enum": ["internal", "protected", "workload"] },
        "policy": { "type": ["string", "null"] },
        "callers": { "type": "array", "items": { "enum": ["User", "Service", "Workload", "System", "Agent", "Device"] } }
      }
    },
    "binding": {
      "type": "object",
      "required": ["type"],
      "properties": {
        "type": { "enum": ["http", "mcp", "transport"] },
        "method": { "type": "string" }, "pattern": { "type": "string" },
        "tool": { "type": "string" },
        "transport": { "type": "string" }, "destination": { "type": "string" },
        "direction": { "enum": ["publish", "send", "subscribe"] },
        "subscribes": { "type": "array", "items": { "type": "string" } },
        "dynamic": { "type": "boolean" },
        "source": { "type": "string" }
      }
    },
    "ordering": {
      "type": ["object", "null"],
      "properties": {
        "key": { "type": "string" },
        "keySource": { "enum": ["attribute", "rule", "saga-correlation", "explicit"] },
        "scope": { "enum": ["native", "sharded", "consumer", "local-queue"] },
        "shards": { "type": ["integer", "null"] },
        "onPoison": { "enum": ["ParkKey", "SkipAndContinue"] }
      }
    },
    "contract": {
      "type": "object",
      "required": ["name", "version", "direction", "schema", "compatibility"],
      "properties": {
        "name": { "type": "string" },
        "version": { "type": "integer", "minimum": 1 },
        "direction": { "enum": ["publish", "send", "consume"] },
        "clrType": { "type": "string" },
        "delivery": { "enum": ["Durable", "BestEffort"] },
        "orderingKey": { "type": ["string", "null"] },
        "topicTemplate": { "type": ["string", "null"] },
        "encrypted": { "type": "boolean" },
        "personalData": { "type": "array", "items": { "type": "string" } },
        "expiresSeconds": { "type": ["integer", "null"] },
        "transport": { "type": ["string", "null"] },
        "codecs": { "type": "array", "items": { "type": "string" } },
        "compatibility": { "enum": ["Full", "Backward"] },
        "upcastsTo": { "type": ["integer", "null"] },
        "deprecated": { "type": "boolean" },
        "schema": { "$ref": "https://json-schema.org/draft/2020-12/schema" }
      }
    }
  }
}
```

Field notes:
- `access.callers` is the caller-kind list for each route. Design, not built: the diff tool derives a per-caller-kind exposure index from it (for example, every route an `Agent` can reach) for review reports; the index is not stored.
- `pipeline` entries are strings. Built: `Telemetry`, `Admission` and `Access`, then `Validator:{Type}`, `ResourceAuthorizer:{Type}`, `Behavior:{Type}`, `Before:{Type}`, `Handler:{Type}`, `After:{Type}` and `Finally:{Type}`, with generic types named by their open name. Design intent: fixed stages by name (`Telemetry`, `Admission`, `Access`, `RateLimit`, `Validation`, `ResourceAuthorization`, `UnitOfWork`), `Behavior:{Type}({Order})`, `Before:{Type}`, `After:{Type}`, `AfterCommit:{Type}`, `Finally:{Type}`, `ExceptionHandler:{Type}`, `ExceptionAction:{Type}` and `Handler:{Type}`.
- `notes` records generator decisions a reviewer should see, such as a `Parallel` publish strategy downgraded inside a unit of work, or a global behavior that could not be woven into a module route.
- `bindings[].dynamic` is `true` when the generator could not read a constant pattern, tool name or destination; `source` then gives the file and line.

### Not built: Contract schemas

::: warning Not built
The contract schema section is design intent. It is not built and was not verified against the code. The built tool is described in the status banner at the top of the page.
:::

Each contract carries a JSON Schema 2020-12 document computed **at compile time** from the Roslyn type model and the serializer options above, not by running `JsonSchemaExporter`, so CI never executes user code to get schemas.

| C# construct | Schema |
|---|---|
| Property | `properties.{wireName}`; wire name from `[JsonPropertyName]` or the naming policy |
| Required (non-nullable without default, `required`, `[JsonRequired]`) | Listed in `required` |
| Nullable reference or value type | `"type": [T, "null"]` |
| Numbers | `"type": "integer"` with `"format": "int32"` or `"int64"`; `"type": "number"` with `"format": "decimal"` or `"double"` |
| `Guid`, `DateTimeOffset` | `"type": "string"` with `"format": "uuid"` or `"date-time"` |
| Enum (as string) | `"enum": [...]` of wire names |
| Collections | `"type": "array"`, `items`; dictionaries as `additionalProperties` |
| Nested contract | `$ref` into `$defs` |
| Closed hierarchy | `oneOf` of `$ref`s plus `x-sinew-discriminator: { "propertyName": "$type", "mapping": { ... } }` |
| Property with a custom `[JsonConverter]` | `x-sinew-opaque: "{ConverterType}"` |

## Algorithms

### Not built: Building the manifest

::: warning Not built
Only step 1 is built, in the form of `[assembly: SinewRoute]` attributes that the generator emits. The tool finds the module assemblies by following the target's assembly references within its output folder, not by an `[assembly: SinewManifest]` marker. Compile-time bindings, configuration bindings, transport resolution and the merge of fragments are design intent.
:::

1. **Fragments.** For the host project and every referenced assembly that carries `[assembly: SinewManifest]`, read the fragment with `System.Reflection.Metadata` (no assembly loading, no code execution).
2. **Compile-time bindings.** `MapCommand`, `MapQuery`, `MapStream`, `MapMcpTools` entries, constant `o.Route(...).To(...)` and `o.Topics.Allow(...)` calls and `AsSystem` call sites are already in the host fragment.
3. **Configuration bindings.** Read `appsettings.json` and `appsettings.{environment}.json` (environment from `--environment`, default `Production`) for `Sinew:Routes`, `Transports` and `Topics`. Environment variables, user secrets and key vaults are not read, so the result is reproducible in CI and contains no secrets.
4. **Resolve transport bindings.** For each route with a wire name, find the first matching route pattern and record `{ "type": "transport", "transport", "destination", "direction" }`. Consumer routes record `subscribes` with the wire names they handle.
5. **Merge.** Concatenate routes and contracts; a route ID or (contract name, version) defined by two fragments is an error. Contract entries with the same name and version but different schemas (for example, a producer and a consumer compiled against different contract package versions in one host) are an error.
6. **Canonicalize** and write.

### Not built: Startup check

::: warning Not built
The startup check is design intent. It is not built and was not verified against the code. The built tool is described in the status banner at the top of the page.
:::

1. The host computes its runtime bindings: endpoints registered through generated bindings, MCP tools, transport subscriptions and send routes after configuration binding.
2. It compares them with the embedded manifest fragments merged with the active configuration, using the same resolution as the CLI.
3. A runtime binding absent from that manifest (for example, a dynamic pattern that resolved to an unexpected value) fails startup when `Manifest:Enforce` is `true` (the default), naming the route and binding. With `false`, it logs a warning.
4. The host logs the SHA-256 of its canonical manifest and exports it as the resource attribute `sinew.manifest.sha256`, so operators can tell which reviewed manifest a running instance corresponds to.

### Not built: Diff

::: warning Not built
The built command is `sinew manifest check <target> --baseline <file> [--fail-on <classes>]`. It compares routes only and exits 1 when a difference is in `--fail-on` (`widening`, `narrowing`, `changed` or `any`; default `any`), 2 when the tool could not run. The algorithm below, with schema comparison and bindings, is design intent.
:::

```text
diff(base, current):
 1  validate both against the schema; accept manifestVersion N and N-1 (upgrade N-1 in memory)
 2  index elements by identity:
      route            -> id
      binding          -> (route id, type, method+pattern | tool | transport+destination+direction)
      contract         -> (name, version)
      topic pattern    -> string
      elevation        -> (from, to)
 3  for each identity in base ∪ current: classify(base element, current element) with the rule tables below
 4  for each changed contract schema: compareSchema(base.schema, current.schema, contract.compatibility)
 5  annotate likely renames (a removed and an added route with the same handler type), without reclassifying
 6  emit change records { class, rule, path, before, after } and a summary per class
 7  exit 1 if any record's class is in --fail-on, else 0; exit 2 if the tool could not run
```

Classes: `Widening`, `Narrowing`, `Breaking`, `Compatible`, `Review` (semantic risk the tool cannot decide; never fails unless `--fail-on review`), `NewVersion`, and `Changed` (informational).

### Not built: Access rules

::: warning Not built
Built for the route subset: A1, A2, A4, A5, A10 and A11, plus R1 for an internal route added, removed or changed. A3, A6 to A9 and A12 need bindings, elevations, topics, encryption attributes or admission attributes that are not built.
:::

| Change | Class | Rule ID |
|---|---|---|
| Route added with any binding, or internal route gains `[Access]` | Widening | A1 |
| Caller kind added to `access.callers` | Widening | A2 |
| Binding added (HTTP endpoint, MCP tool, transport subscription) | Widening | A3 |
| Policy name changed | Widening (a reviewer decides whether the new policy is weaker) | A4 |
| Resource authorizer removed | Widening | A5 |
| Route starts accepting `System`, or a new `systemElevations` entry | Widening | A6 |
| Topic template added, or allowed pattern added or broadened | Widening | A7 |
| Dynamic binding added | Widening | A8 |
| `[Encrypted]` turned off, or a personal-data property added to an unencrypted contract | Widening | A9 |
| Caller kind removed, binding removed, route made internal | Narrowing | A10 |
| Behavior or hook added to or removed from a route's pipeline | Changed (listed in the report so a lost audit behavior is visible) | A11 |
| Admission priority or rate limit changed | Changed | A12 |

**Topic pattern containment.** A current pattern is a widening unless every concrete topic it matches is matched by some base pattern. Patterns are dot-separated segments where `*` (and a template placeholder such as `{region}`) matches exactly one segment and `#` matches zero or more. Containment `covers(A, B)` is decided by dynamic programming over segment positions: a literal in B is covered by the same literal, `*` or `#` in A; a `*` in B only by `*` or `#` in A; a `#` in B only by `#` in A. `pricing.au.*` is covered by `pricing.*.*` and by `pricing.#`; `pricing.#` is not covered by `pricing.*.*`.

### Not built: Schema compatibility rules

::: warning Not built
Schema comparison is design intent. It is not built and was not verified against the code. The built tool is described in the status banner at the top of the page.
:::

Two contracts with the same name and version are compared node by node, following `$ref`s with a visited set for recursive types. "Old reader" means a consumer built against the base schema; "new reader" one built against the current schema.

| Change at the same version | `Full` | `Backward` | Reason |
|---|---|---|---|
| Add an optional property | Compatible | Compatible | Old readers skip unknown members; new readers get the default |
| Add a required property | Breaking | Breaking | Old messages lack it |
| Optional property becomes required | Breaking | Breaking | Old messages may lack it |
| Required property becomes optional (or nullable) | Breaking | Compatible | New producers may omit it; old readers require it |
| Remove an optional property | Review | Review | Deserialization still works; readers that relied on the value now see the default |
| Remove a required property | Breaking | Compatible | Old readers require it |
| Change a property's type | Breaking | Breaking | Payloads fail or change meaning |
| `int32` to `int64` | Breaking | Compatible | Old readers overflow on large values |
| Rename a wire name (with no `[JsonPropertyName]` keeping it) | Breaking | Breaking | Equivalent to remove plus add |
| Add an enum value | Breaking | Compatible | Old readers reject unknown string values |
| Remove an enum value | Breaking | Breaking | New readers reject old messages that use it |
| Add a case to a closed hierarchy | Breaking | Compatible | Old readers reject the unknown discriminator |
| Remove a case, or change the discriminator name or a mapping value | Breaking | Breaking | Old messages no longer resolve |
| Opaque (custom converter) property changes converter or CLR type | Review | Review | The tool cannot see inside a converter |
| Change `[Message]` name | Not a change: a different contract | — | Names are identities |
| Change `orderingKey` | Breaking | Breaking | Ordered consumers would interleave keys |
| Change `delivery` (`Durable` to `BestEffort`) | Review | Review | Loss tolerance changed |
| `[Encrypted]` turned on | Review | Review | Every reader needs key access first |
| Serializer options in the manifest change | Breaking | Breaking | Every contract's wire shape may change |
| A new version of an existing name appears | NewVersion | NewVersion | Allowed; the rollout order is checked by reviewers |

Collections and dictionaries are compared through their element schemas; nullability of elements follows the property rules. A contract that disappears from a producer's manifest is `Review`; from a consumer's, `Compatible`.

These rules assume the serializer options recorded in the manifest (unknown members skipped, nullable annotations and required constructor parameters respected, enums as strings). Because those options are fixed by the generator, the rules hold for every contract the generator emits metadata for. Contracts that use a hand-written `JsonSerializerContext` (the generator's escape hatch) are compared with the same rules, and any option that differs from the defaults is recorded in that contract's schema as `x-sinew-options`, with changes classified as `Breaking`.

### Not built: Report format

::: warning Not built
The built tool prints text only. The JSON report and `--format` are design intent.
:::

```json
{
  "summary": { "widening": 1, "breaking": 0, "review": 1, "narrowing": 0, "compatible": 2, "changed": 1 },
  "changes": [
    { "class": "Widening", "rule": "A2", "path": "routes[Shop.Orders.GetOrderStatus].access.callers",
      "before": ["User"], "after": ["User", "Agent"] },
    { "class": "Review", "rule": "schema.remove-optional", "path": "contracts[orders.order-placed@1].schema.properties.currency",
      "before": { "type": ["string", "null"] }, "after": null }
  ]
}
```

`--format markdown` renders the same records as a pull-request comment grouped by class; `--format text` is for logs.

## Not built: CI integration and baselines

::: warning Not built
The built flow is a committed manifest file plus `sinew manifest check` in CI. The target-branch and released-manifest baselines, SNW0103 and SNW0104 are design intent. The [manifest guide](/guide/security/manifest) describes what you can run.
:::

| Baseline | Where it lives | Used for |
|---|---|---|
| Committed manifest | `sinew-manifest.json` next to the host project, owned by security reviewers in `CODEOWNERS` | Stale check (`--fail-on any` against freshly generated output) and access review on every pull request; `AdditionalFiles` input for SNW0103 |
| Target-branch manifest | The same file on the target branch (`git show origin/main:...`) | Diff shown in the pull request; fails on `breaking` |
| Released manifest | Published by the release pipeline as a build artefact and stored at `manifest/released.json` (or read from the release tag) | Schema compatibility against what is actually deployed; `SinewManifestBaseline` MSBuild property for SNW0104 |

Why two schema baselines are needed: the target branch may already contain unreleased changes, so comparing only with it would let two pull requests each make a "compatible" change whose sum breaks the released version. SNW0104 and the release gate compare with the released manifest; the pull-request gate compares with the target branch for review.

The flow that makes widening reviewable:
1. A pull request that widens access must update the committed manifest, or the stale check fails.
2. Branch protection requires code-owner review, and security reviewers own the manifest file.
3. The diff comment shows reviewers exactly which rules fired.

The GitHub Actions sample is in the [guide](/guide/security/manifest#ci-gate).

## Not built: Concurrency and failure analysis

::: warning Not built
Only the "developer forgets to regenerate" row (a manifest check against the committed file) applies to the built tool.
:::

| Failure | Detection | Recovery | Invariant kept |
|---|---|---|---|
| Developer forgets to regenerate the manifest | Stale check | Build fails with the regenerate command | The committed file always matches the code |
| Widening merged without security review | Code-owner rule on the manifest file | Merge blocked | Every widening is approved by an owner |
| Runtime binding not in the manifest | Startup check | Startup fails (`Manifest:Enforce`) | No running binding escapes review |
| Two fragments define one route or contract differently | Merge step | Error naming both assemblies | One definition per identity |
| Manifest from an older tool version | `manifestVersion` | Upgraded in memory (N−1) or error (older) | The diff never misreads a format |
| Configuration differs between environments | `--environment` per pipeline | Generate and gate one manifest per environment that differs | Each deployed environment has a reviewed manifest |

## Performance considerations

- Fragment extraction reads assembly metadata only; no assembly is loaded.
- The diff is linear in the number of elements plus the size of changed schemas; the topic containment check is quadratic in pattern length, which is tiny.
- At startup the host compares binding sets once; cost is proportional to the number of bindings.

## Not built: Configuration

::: warning Not built
The built tool takes `--configuration` and `--framework` (which build to read), `--baseline`, `--fail-on`, `--out` and `--manifest`. No `Sinew:Manifest:*` key, MSBuild property or `--environment` or `--format` option exists.
:::

| Setting | Default | Meaning |
|---|---|---|
| `Sinew:Manifest:Enforce` | `true` | Refuse to start when a runtime binding is missing from the manifest |
| MSBuild `SinewManifestBaseline` | Not set (falls back to the committed manifest) | Released manifest used by SNW0104 |
| MSBuild `SinewEmitManifest` | `true` | Embed fragments |
| CLI `--environment` | `Production` | Which `appsettings.{environment}.json` supplies transport routes |
| CLI `--fail-on` (built) | `any` (every class: `widening`, `narrowing`, `changed`) | Classes that produce exit code 1. The design's default was `widening,breaking`; the built tool fails on any difference so a committed manifest never goes stale |
| CLI `--format` | `text` | `text`, `markdown`, `json`. Not built: the tool prints text only |

## Not built: Observability

::: warning Not built
No startup log, resource attribute or SHA-256 export exists. Only `sinew explain` is built, and it prints the route's access and pipeline stages only; the ordering, topic, bindings and transport capabilities in the list below are design intent.
:::

- Startup log: manifest SHA-256, number of routes and bindings, and any enforcement warnings.
- Resource attribute `sinew.manifest.sha256` on traces and metrics.
- `sinew explain <MessageType>` prints a route's manifest entry: pipeline order, ordering, topic, bindings and the transport capabilities it needs.

## Not built: Testing

::: warning Not built
Only the route subset and its rules are tested. Schema, containment and startup-enforcement tests belong to the unbuilt parts.
:::

- **Golden manifests** for the e-commerce sample, regenerated in CI and compared byte for byte.
- **Rule tests:** one test per rule ID with a minimal before and after manifest.
- **Schema rule tests:** generated contract pairs for every row of the compatibility table, checked against actual System.Text.Json behaviour: serialize with the old type, deserialize with the new, and the reverse, on both target frameworks. The table is only correct if these tests agree with it.
- **Containment property tests:** random patterns and topics; `covers(A, B)` must agree with brute-force matching over generated topics.
- **Startup enforcement:** a host with an extra binding must fail to start.

## Not built: Startup reports

::: warning Not built
The host writes no startup report and reads no `Diagnostics:*` key. This section was moved from the diagnostics guide. A few single checks do exist and stop the start with their own message: the consumer host refuses an ordered subscription on a transport that cannot order, and the Service Bus transport checks that its entities exist ([transports overview](/guide/transports/#startup-checks)). The table names types and options that do not exist (a `ScaleTier`, Kafka, claim check, a Cosmos DB store); they are examples of the design.
:::

At startup the host would validate its configuration against the manifest and the transports, and write a report to the `Sinew.Startup` log category. Errors would stop the host; warnings would not.

| Check | Severity | Example message |
|---|---|---|
| Transport capability versus route needs | Error | `Route 'orders.*' requires per-key ordering by OrderId, but transport 'events' (RabbitMq, classic queue) cannot order across competing consumers. Fix: .Sharded(n) on the route, or use a quorum queue with single active consumer.` |
| Runtime bindings versus manifest | Error | `Endpoint POST /orders/bulk is bound to Shop.Orders.PlaceOrder but is not in the embedded manifest. Rebuild, or regenerate the manifest.` |
| Missing store for durable routes | Error | `Shop.Orders.OrderPlaced is Durable but no message store is configured.` |
| Dedupe retention versus redelivery horizon | Warning | `Kafka topic 'orders' retains 14 days; dedupe retention is 7 days. Replays older than 7 days can apply effects twice.` |
| Non-atomic dedupe | Warning | `ReserveStock writes outside the dedupe record's transaction (Cosmos DB, different partition). Declared HandlerIsIdempotent.` |
| Claim check without encryption key | Error in Production | `Claim check is enabled but no key provider is configured.` |
| Tier defaults that cannot apply | Warning | `ScaleTier T3 selects OffsetCheckpoint, but route 'payments.*' uses AzureServiceBus. Using Inbox.` |

| Key | Default | Meaning |
|---|---|---|
| `Diagnostics:StartupReport` | `Log` | `Log`, `File` (writes `sinew-startup.json`) or `None` |
| `Diagnostics:FailOnWarnings` | `false` | Treat startup warnings as errors; recommended in CI and staging |

Every message would name the route, say what is wrong and say how to fix it.

## Open questions

- A central contract registry that checks a producer's change against every consumer's compiled schema across repositories.
- Whether removing an optional property should be `Breaking` under `Full` (the guide pages currently differ on this).
- Whether `Review` changes should require an explicit acknowledgement file in the pull request.

## Related

- [Manifest and CI gate](/guide/security/manifest)
- [Messages and schema compatibility](/guide/messages)
- [Versioning and compatibility](/design/versioning-and-compatibility)
- [Source generator](/design/source-generator)
- [Analyzers](/reference/analyzers)
- [Diagnostics](/guide/diagnostics)
