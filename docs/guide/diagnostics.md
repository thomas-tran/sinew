---
title: "Diagnostics and the sinew CLI"
description: "The sinew command line tool and the diagnostics Sinew reports at build time and startup."
type: guide
area: tooling
verified: 3a2d6c4
---

# Diagnostics

Sinew moves as many mistakes as possible to build time, and makes the rest visible from the command line. This page covers the `sinew` CLI, the startup checks and an overview of the analyzers. Use it when you want to know what a route actually does, or what is sitting in quarantine.

::: warning What is built
The tool has these commands: `manifest`, `manifest check`, `explain`, `topology`, `topology check`, `environment check` and `quarantine`. `topology` and `environment` are new in `1.1.0-rc.1`. The `manifest` commands, `explain` and `environment check` take a target: a built assembly, a project, or a folder that holds one project. `topology` takes a file the service wrote, and `quarantine` the address of a running service (`--url`). Installed as a global tool, the command is `sinew`; installed as a local tool, run it as `dotnet sinew`. Planned, not yet available: `diff`, `schedule` and `store` commands, and the `--project`, `--environment` and `--format` options.
:::

## Quick start

```bash
dotnet tool install --global Sinew.Tool --version 1.1.0-rc.1      # or as a local tool: dotnet new tool-manifest && dotnet tool install Sinew.Tool --version 1.1.0-rc.1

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

`Sinew.Tool` is a .NET tool. `manifest`, `manifest check` and `explain` read the routes the source generator records in a built assembly, with `System.Reflection.Metadata`, without loading it. They also read the assemblies the target references in its output folder. A project target is built first. `topology` reads JSON files, `environment check` asks `dotnet` for its versions and reads the files of a build, and `quarantine` calls the endpoints a running service maps.

| Command | What it does | Reads |
|---|---|---|
| `manifest <target>... [--out <file>]` | Writes the route manifest as JSON, to standard output without `--out` | Built assemblies |
| `manifest check <target>... --baseline <file> [--fail-on <classes>]` | Compares the routes with a committed manifest. Exit code 1 when a difference is in `--fail-on` (`widening`, `narrowing`, `changed` or `any`; default `any`) | Built assemblies and the baseline |
| `explain <message full name> (<target>... \| --manifest <file>)` | Prints the route's access and its pipeline stages in execution order | Built assemblies, or a manifest file |
| `topology <file>` | Shows what a service sends and receives, and which identity needs which right on the broker | A file the service wrote |
| `topology check <file> --baseline <file>` | Compares two topology files. Exit code 1 on any difference | Two files |
| `environment check [<target>...]` | Checks the SDK, the installed runtimes and the versions of the Sinew packages. Exit code 1 when a check fails | `dotnet`, and the files next to a built assembly |
| `quarantine list\|show\|replay\|discard` | Lists, reads, replays or discards quarantined messages | The service's quarantine endpoints |

For a project target, `--configuration` (default `Release`) and `--framework` choose which build to read. A project that targets several frameworks needs `--framework`.

### explain

`explain` takes the full name of the message type, which is its route ID, for example `Shop.Orders.PlaceOrder`. When no route has that name it exits with code 2 and lists up to five route IDs that contain the text. With `--manifest <file>` it reads a committed manifest instead of an assembly. Use it in code review when it is unclear whether a behavior covers a route.

### topology

Destinations, contracts and subscriptions are arguments of the calls in `AddSinewMessaging`, so they exist only at run time. A built assembly does not contain them, and the tool does not run your application. The application writes the file itself, from a host that is built and not started:

<<< @/../samples/DocSamples/Topology.cs#write-topology{csharp}

```bash
dotnet run --project src/Shop.Orders -- --write-topology topology.json
sinew topology topology.json
```

```text
Transport: service-bus (ordering: none)

Sends (1)
DESTINATION  CONTRACT           VERSION  ORDERING KEY  ENCRYPTED  THROUGH
orders       shop.order-placed  1        yes           no         outbox

Subscriptions (1)
CONSUMER  SOURCE    MODE       ORDERED
billing   payments  competing  no

Rights (3), without the right to create or inspect entities
IDENTITY          RIGHT    KIND   ENTITY
consumer:billing  receive  queue  payments
consumer:billing  send     queue  payments
relay             send     topic  shop-orders
```

`payments` is not under Sends because its contract was added with `inboundOnly: true`. Its consumer needs `send` too: on a Service Bus queue without sessions, a delayed retry is a scheduled copy.

Commit the file and compare it in CI, as with the route manifest. A new destination or right then shows in review before someone grants it:

```bash
sinew topology check topology.json --baseline docs/topology.json
```

**Rights.** `relay` is the process that runs the outbox relay, `application` the one that uses `IDirectPublisher`, and `consumer:<name>` the one that runs that subscription. When one process runs them all, its identity needs all the rights. A consumer can need to send too: a delayed retry or a rejected message goes to a queue on some transports.

**What the list does not say:**

- The right to create, inspect or manage entities. It depends on the topology mode of the transport ([Service Bus](/guide/transports/azure-service-bus#existing-topology-the-default), [RabbitMQ](/guide/transports/rabbitmq#queues-exchanges-and-topology)).
- A contract that the service only receives, unless it was added with `inboundOnly: true`. Without the flag it is listed as sent.
- Senders and receivers that the application creates itself, and a direct publish without `PublishDirect`.
- Broker names for a transport that does not implement `ITransportTopology`, such as the in-memory one. Its entries have the kind `destination` and the logical name.

The file holds names only: no host name, connection string or credential. The names of queues and contracts still describe your system, so treat the file as you treat the source code. The tool creates nothing on a broker and writes no Bicep or Terraform.

### environment check

```bash
sinew environment check                                                      # the SDK only
sinew environment check src/Shop.Orders/bin/Release/net10.0/Shop.Orders.dll  # the runtimes and packages of a build
```

```text
ok    Shop.Orders: runtime Microsoft.NETCore.App 10.0.0 is satisfied by 10.0.15, 10.0.16
ok    Shop.Orders: runtime Microsoft.AspNetCore.App 10.0.0 is satisfied by 10.0.15, 10.0.16
fail  Shop.Orders: Sinew packages of different versions: 1.0.0 (Sinew, Sinew.Abstractions), 1.1.0 (Sinew.Messaging). Use one version for all of them
```

| Check | When | Rule |
|---|---|---|
| SDK | No target, or a project target | `dotnet --version` in the current folder, which honours `global.json`, is 10.0.100 or later |
| Runtimes | The target has a `runtimeconfig.json` | Each runtime it names is installed, under its roll-forward setting or `DOTNET_ROLL_FORWARD` |
| Packages | The target has a `deps.json` | The [Sinew packages](/reference/packages) in it have one version, because they are tested together |

A check that cannot run prints `skip` with the reason. A target with nothing to check, or without a Sinew package, exits 2. The check asks the `dotnet` on the path; an application started with another `DOTNET_ROOT` or architecture can find other runtimes. A package that leaves nothing in the build output, such as an analyzer, is not seen. The check does not contact a broker or a database: the host does that at start.

### quarantine

Built. The quarantine commands call the endpoints a service maps with `MapSinewQuarantine`, which enforce the access policy you name and record the caller's `sub` as the actor. The tool never opens the service's database or runs its code. It reads the bearer token from the environment variable `SINEW_TOKEN`, or from the variable named by `--token-env`; there is no `--token` option. Mapping the endpoints, the token, the filters and the exit codes are on the [quarantine page](/guide/durability/quarantine#command-line-and-endpoints).

```bash
export SINEW_TOKEN=$(az account get-access-token --resource api://inventory-admin --query accessToken -o tsv)

sinew quarantine list --url https://inventory.example.com/sinew/quarantine --reason unknown-sku
sinew quarantine list --group --url https://inventory.example.com/sinew/quarantine
sinew quarantine replay q-0193a1f2 --url https://inventory.example.com/sinew/quarantine
sinew quarantine replay --all --reason unknown-sku --rate 5 --url https://inventory.example.com/sinew/quarantine
sinew quarantine discard q-0193a1f2 --note "Test order from the load rehearsal" --url https://inventory.example.com/sinew/quarantine
```

```text
ID          CONSUMER   REASON       TENANT  DELIVERIES  STATUS  QUARANTINED
q-0193a1f2  inventory  unknown-sku  -       3           active  2026-12-09 08:15:02Z
1 quarantined message.
```

`replay --all` replays one message at a time, at most `--rate` per second, and stops at the first failure unless `--stop-after` allows more. Not built, and not accepted by the tool: `--since`, `--fingerprint`. Replay goes through the consumer's inbox, so deduplication still applies.

## Startup checks

The host writes no startup report and reads no `Diagnostics:*` key. What exists are single checks that stop the start with their own message, for example the consumer host refuses an ordered subscription on a transport that cannot order, and the Service Bus transport checks that its entities exist. The built checks are listed on [configuration](/guide/configuration#startup-validation) and in the [transports overview](/guide/transports/#startup-checks). A report that lists every problem at once, checked against the manifest, is not built; it is kept in the [manifest design](/design/manifest#not-built-startup-reports).

## Analyzers overview

The generator and the analyzers ship inside the `Sinew` package and run in the IDE and in every build. The built rules are SNW0001 to SNW0009, SNW0011, SNW0012 and SNW0016 to SNW0018 (handlers, batch handlers, behaviors, behaviors over events, extensions without a handler and types the generated code cannot use), SNW0201 (blocking on async in a handler) and SNW0601 (personal data in a message that is not encrypted). SNW0001, SNW0201 and SNW0601 have a code fix. The [analyzer reference](/reference/analyzers) lists every built rule with its severity and when it is reported.

Planned, not yet available: SNW0101 (bound route without `[Access]`), SNW0103 (access widened), SNW0104 (breaking schema change), and the rules for durability, ordering and topics, sagas and hooks, and modules (SNW0202 to SNW0501).

## Failure behaviour

- The CLI exits `0` on success, `1` when a check fails (`manifest check` found a violation, `topology check` a difference, `environment check` a failed check, or a quarantine operation did not succeed), and `2` when it cannot run.
- The quarantine commands exit `2` when the service answers 401 or 403, for example because the token does not satisfy the policy the service named in `MapSinewQuarantine`. Nothing is changed.
- A project target that does not build stops the tool: it prints the build output and exits `2`.

## Limits and security considerations

- **The CLI can run your project's build.** When the target is a `.csproj` or a folder that holds one, `sinew` runs `dotnet build` on it and then `dotnet msbuild` to find the output path. That executes the project's MSBuild targets and analyzers, which is code from the project. Point the tool only at a project you would build anyway. Opening an untrusted project here is the same as building it.
- **The safe route is a built assembly.** When the target is an assembly, `sinew` reads its metadata with `System.Reflection.Metadata` and does not load or run it.
- **The tool says so before it builds.** Before a project build it writes one line to standard error (`building <project>: this runs the project's build code. Pass a built assembly (.dll) instead for a project you do not trust.`), so the manifest on standard output stays clean. `sinew --help` states the same. There is no flag that skips the build or the notice.
- **The manifest and the topology are descriptions, not proof.** Any assembly can contain a forged manifest, and a topology file is what someone put in it. Do not use the tool's output as an authorization decision.

## Related

- [Manifest and CI gate](/guide/security/manifest)
- [Analyzer reference](/reference/analyzers)
- [Quarantine](/guide/durability/quarantine)
- [ADR T1: topology and environment check](/adr/T1-topology-and-environment-check)
- [Observability](/guide/observability)
- [Scheduling](/guide/messaging/scheduling)
