---
title: "Diagnostics and the sinew CLI"
description: "The sinew command line tool and the diagnostics Sinew reports at build time and startup."
type: guide
area: tooling
verified: af13b92
---

# Diagnostics

Sinew moves as many mistakes as possible to build time, and makes the rest visible from the command line. This page covers the `sinew` CLI, the planned startup reports, and an overview of the analyzers. Use it when you want to know what a route actually does, or what is sitting in quarantine.

::: warning What is built
The tool has four commands: `manifest`, `manifest check`, `explain` and `quarantine`. The first three take a target: a built assembly, a project, or a folder that holds one project. `quarantine` takes the address of a running service (`--url`). Installed as a global tool, the command is `sinew`; installed as a local tool, run it as `dotnet sinew`. Planned, not yet available: `diff`, `topology`, `schedule` and `store` commands, and the `--project`, `--environment` and `--format` options.
:::

## Quick start

```bash
dotnet tool install --global Sinew.Tool --version 1.0.0-rc.1.3      # or as a local tool: dotnet new tool-manifest && dotnet tool install Sinew.Tool --version 1.0.0-rc.1.3

sinew explain Shop.Orders.PlaceOrder src/Orders.Api/bin/Release/net10.0/Orders.Api.dll
```

```text
Shop.Orders.PlaceOrder (command)
  Access: protected, policy "Orders.Place", callers: Service, User, Workload
  Pipeline, in execution order:
    1. Telemetry - starts the dispatch activity and records metrics
    2. Admission - rejects the dispatch when the nesting limit is reached or the deadline of the caller has passed
    3. Access - requires a caller of an allowed kind, then evaluates the policy when there is one; fails closed
    4. Validator Shop.Orders.PlaceOrderValidator - validates the message; a failure stops the dispatch before any behavior or handler
    5. Behavior Shop.Platform.Timing - wraps every stage after it, in the order listed
    6. Handler Shop.Orders.PlaceOrderHandler - handles the message
```

## The CLI

`Sinew.Tool` is a .NET tool. `manifest`, `manifest check` and `explain` read the routes the source generator records in a built assembly, with `System.Reflection.Metadata`, without loading it. They also read the assemblies the target references in its output folder. A project target is built first. `quarantine` calls the endpoints a running service maps.

| Command | What it does | Reads |
|---|---|---|
| `manifest <target>... [--out <file>]` | Writes the route manifest as JSON, to standard output without `--out` | Built assemblies |
| `manifest check <target>... --baseline <file> [--fail-on <classes>]` | Compares the routes with a committed manifest. Exit code 1 when a difference is in `--fail-on` (`widening`, `narrowing`, `changed` or `any`; default `any`) | Built assemblies and the baseline |
| `explain <message full name> (<target>... \| --manifest <file>)` | Prints the route's access and its pipeline stages in execution order | Built assemblies, or a manifest file |
| `quarantine list\|show\|replay\|discard` | Lists, reads, replays or discards quarantined messages | The service's quarantine endpoints |

For a project target, `--configuration` (default `Release`) and `--framework` choose which build to read. A project that targets several frameworks needs `--framework`.

### explain

`explain` takes the full name of the message type, which is its route ID, for example `Shop.Orders.PlaceOrder`. When no route has that name it exits with code 2 and lists up to five route IDs that contain the text. With `--manifest <file>` it reads a committed manifest instead of an assembly. Use it in code review when it is unclear whether a behavior covers a route.

### quarantine

Built. The quarantine commands call the endpoints a service maps with `MapSinewQuarantine`, which enforce the access policy you name and record the caller's `sub` as the actor. The tool never opens the service's database or runs its code. It reads the bearer token from the environment variable `SINEW_TOKEN`, or from the variable named by `--token-env`; there is no `--token` option. Mapping the endpoints, the token, the filters and the exit codes are on the [quarantine page](/guide/durability/quarantine#command-line-and-endpoints).

```bash
export SINEW_TOKEN=$(az account get-access-token --resource api://inventory-admin --query accessToken -o tsv)

sinew quarantine list --url https://inventory.example.com/sinew/quarantine --reason unknown-sku
sinew quarantine replay q-0193a1f2 --url https://inventory.example.com/sinew/quarantine
sinew quarantine discard q-0193a1f2 --note "Test order from the load rehearsal" --url https://inventory.example.com/sinew/quarantine
```

```text
ID          CONSUMER   REASON       TENANT  DELIVERIES  STATUS  QUARANTINED
q-0193a1f2  inventory  unknown-sku  -       3           active  2026-12-09 08:15:02Z
1 quarantined message.
```

Not built, and not accepted by the tool: `--since`, `--group-by`, `--rate`, `--fingerprint`. Replay goes through the consumer's inbox, so deduplication still applies.

## Startup reports

::: warning Planned, not yet available
The host writes no startup report and reads no `Diagnostics:*` key. This section is the design. A few single checks do exist and stop the start with their own message, for example the consumer host refuses an ordered subscription on a transport that cannot order, and the Service Bus transport checks that its entities exist ([transports overview](/guide/transports/#startup-checks)).
:::

At startup the host validates its configuration against the manifest and the transports, and writes a report to the `Sinew.Startup` log category. Errors stop the host; warnings do not.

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

Every message names the route, says what is wrong and says how to fix it.

## Analyzers overview

The generator and the analyzers ship inside the `Sinew` package and run in the IDE and in every build. The built rules are SNW0001 to SNW0009, SNW0011 and SNW0012 (handlers, behaviors and types the generated code cannot use), and SNW0201 (blocking on async in a handler). SNW0001 and SNW0201 have a code fix. The [analyzer reference](/reference/analyzers) lists every built rule with its severity and when it is reported.

Planned, not yet available: SNW0101 (bound route without `[Access]`), SNW0103 (access widened), SNW0104 (breaking schema change), and the rules for durability, ordering and topics, sagas and hooks, modules and data protection (SNW0202 and up).

## Failure behaviour

- The CLI exits `0` on success, `1` when a check fails (`manifest check` found a violation, or a quarantine operation did not succeed), and `2` when it cannot run.
- The quarantine commands exit `2` when the service answers 401 or 403, for example because the token does not satisfy the policy the service named in `MapSinewQuarantine`. Nothing is changed.
- A project target that does not build stops the tool: it prints the build output and exits `2`.

## Limits and security considerations

- **The CLI can run your project's build.** When the target is a `.csproj` or a folder that holds one, `sinew` runs `dotnet build` on it and then `dotnet msbuild` to find the output path. That executes the project's MSBuild targets and analyzers, which is code from the project. Point the tool only at a project you would build anyway. Opening an untrusted project here is the same as building it.
- **The safe route is a built assembly.** When the target is an assembly, `sinew` reads its metadata with `System.Reflection.Metadata` and does not load or run it.
- **The tool says so before it builds.** Before a project build it writes one line to standard error (`building <project>: this runs the project's build code. Pass a built assembly (.dll) instead for a project you do not trust.`), so the manifest on standard output stays clean. `sinew --help` states the same. There is no flag that skips the build or the notice.
- **The manifest is a description, not proof.** Any assembly can contain a forged manifest. Do not use the tool's output as an authorization decision.

## Related

- [Manifest and CI gate](/guide/security/manifest)
- [Analyzer reference](/reference/analyzers)
- [Quarantine](/guide/durability/quarantine)
- [Observability](/guide/observability)
- [Scheduling](/guide/messaging/scheduling)
