---
title: "Diagnostics and the sinew CLI"
description: "The sinew command line tool and the diagnostics Sinew reports at build time and startup."
type: guide
area: tooling
verified: af13b92
---

# Diagnostics

Sinew moves as many mistakes as possible to build time, and makes the rest visible at startup or from the command line. This page covers the `dotnet sinew` CLI, the startup reports the host writes, and an overview of the analyzers. Use it when you want to know what a route actually does, why the host refused to start, or what is sitting in quarantine.

::: warning What is built
Only `manifest`, `manifest check` and `explain` exist in stage 2, and they take a target (an assembly, a project or a folder), not `--project`, and are invoked as `sinew`, not `dotnet sinew`. `explain` takes the full message type name and prints the pipeline stages with a one-line description each; the bindings, admission, hooks and publish lines in the sample below, and the other commands in this page, are the target design.
:::

## Quick start

```bash
dotnet tool install --global Sinew.Tool      # or as a local tool: dotnet new tool-manifest && dotnet tool install Sinew.Tool

dotnet sinew explain PlaceOrder --project src/Orders.Api
```

```text
Route      Shop.Orders.PlaceOrder  (command -> Shop.Orders.OrderReceipt)
Handler    Shop.Orders.PlaceOrderHandler
Access     protected  policy=Orders.Place  callers=User,Service,Workload
Bindings   HTTP POST /orders  (202; Idempotency-Key)
Admission  priority=Critical  rate-limit=per-user 5/s
Pipeline
  1  Telemetry           sample=1.0 (route override)
  2  Admission
  3  Access guard        Orders.Place
  4  Rate limit          per-user
  5  Validation          PlaceOrderValidator, DataAnnotations
  6  Resource auth       (none)
  7  Behavior            Shop.Platform.Timing<,>          order=100  (global)
  7  Behavior            Shop.Orders.TenantAudit<,>       order=200  (assembly, Shop.Orders.*)
  8  Unit of work        PostgreSql (Orders); idempotency window 24:00:00
  9  Handler             PlaceOrderHandler
Hooks      after-commit: PushOrderAccepted
Publishes  orders.order-placed v1 -> transport "events" (Kafka), key OrderId, Durable, not encrypted
```

## The CLI

`Sinew.Tool` is a .NET tool. Commands that inspect code load the host project (building it unless `--no-build`) and read the embedded manifest; commands that operate on live data talk to a running service's admin endpoints or to the database.

| Command | What it does | Talks to |
|---|---|---|
| `explain <MessageType>` | Route, access, bindings, pipeline order, ordering key, topic, transport and its capabilities | Project |
| `manifest` | Writes the manifest JSON | Project |
| `diff --base <file>` | Compares manifests; non-zero exit on access widening or breaking schema change | Files |
| `topology --format bicep\|terraform` | Exports broker topology (topics, subscriptions, queues, exchanges, consumer groups) for production | Project |
| `quarantine list\|replay\|discard` | Browse and act on quarantined messages | Service admin API |
| `schedule list\|cancel` | Inspect and cancel scheduled and recurring messages | Service admin API |
| `store migrate\|script` | Apply or print the framework's store schema | Database |

Common options: `--project <path>` (default: current directory), `--environment <name>` (which appsettings to read, default `Production`), `--format text|json` (default `text`).

### explain

`explain` accepts the short type name, full type name or `[Message]` name. Use it in code review when a behavior's constraint or namespace rule makes it unclear whether a route is covered, and when an ordered route behaves unexpectedly: it prints which ordering source won (explicit, `[OrderingKey]`, global rule or saga correlation) and whether the transport orders natively or through sharded publishing.

### topology

```bash
dotnet sinew topology --project src/Orders.Api --environment Production --format terraform -o infra/orders-messaging.tf
```

Auto-provisioning (`ITransport.ProvisionAsync`) is for development only. In production, review and apply the exported topology with your normal infrastructure pipeline, so broker changes go through the same review as code.

### quarantine

Quarantine commands call the admin endpoints of a running service, which enforce an access policy and audit every action. Map them in the service:

```csharp
app.MapSinewAdmin("/_admin/sinew");   // requires policy "Sinew.Operator"
```

```bash
export SINEW_TOKEN=$(az account get-access-token --resource api://orders-admin --query accessToken -o tsv)

dotnet sinew quarantine list --service https://orders.internal --since 2h --group-by fingerprint
dotnet sinew quarantine replay --service https://orders.internal \
    --fingerprint 7f3a9c --rate 50 --reason "INC-2041: gateway contract fixed"
dotnet sinew quarantine discard --service https://orders.internal \
    --id 0193a1f2-7c4e-7d3b-9a51-2f0c8e4b6d10 --reason "Test order from load rehearsal"
```

```text
FINGERPRINT  COUNT  ROUTE                         REASON         FIRST SEEN  LAST SEEN
7f3a9c       214    payments.authorize-payment    HandlerError   09:12:04    09:47:51
             ContractException at PaymentGatewayClient.AuthorizeAsync
c01d2e       3      orders.order-placed           UnknownContract 09:30:10   09:30:12
```

Filters: `--route`, `--reason`, `--tenant`, `--since`, `--fingerprint`. Replay keeps the original message IDs, so deduplication still applies; `--rate` (messages per second, default 50) protects the consumer. Every replay and discard records the operator, reason and outcome. See [quarantine](/guide/durability/quarantine).

### schedule

```bash
dotnet sinew schedule list --service https://orders.internal --message SendCartReminder --due-before 1h
dotnet sinew schedule cancel --service https://orders.internal --id 0193a1f2-...
dotnet sinew schedule list --service https://catalog.internal --recurring
```

Recurring messages can also be paused, resumed and triggered (`schedule pause|resume|trigger --recurring RebuildBestSellers`), all audited.

### store

```bash
dotnet sinew store script --provider SqlServer -o db/sinew.sql        # review and apply yourself
dotnet sinew store migrate --provider PostgreSql --connection "$ORDERS_DB"      # apply directly
```

Scripts are idempotent and never require downtime. With EF Core, add the framework tables to your own migrations instead; see [EF Core store](/guide/stores/entity-framework-core).

## Startup reports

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

Analyzers ship inside the `Sinew` package and run in the IDE and in every build. They fall into six groups:

| Range | Area | Examples |
|---|---|---|
| SNW00xx | Handlers | SNW0001 no handler; SNW0002 two handlers for one command; SNW0003 broadcast message without handler (the generator uses the ID for an unusable type, see the [analyzer reference](/reference/analyzers)); SNW0005 singleton handler with a scoped dependency; SNW0007 generic handler that cannot be closed |
| SNW01xx | Access and contracts | SNW0101 bound route without `[Access]`; SNW0103 access widened; SNW0104 breaking schema change |
| SNW02xx | Async and durability | SNW0201 blocking on async; SNW0202 event outside a transactional route; SNW0204 outbound call without idempotency key |
| SNW03xx | Ordering and topics | SNW0301 two ordering keys; SNW0302 order-breaking error action; SNW0303 unmatched topic |
| SNW04xx | Sagas and hooks | SNW0401 saga does I/O; SNW0402 no correlation property; SNW0403 after-commit writes |
| SNW05xx, SNW06xx | Modules and data protection | SNW0501 cross-module internal call; SNW0601 personal data not encrypted |

Most rules offer a code fix. The [analyzer reference](/reference/analyzers) lists every rule with severity, an example and the fix.

## Failure behaviour

- The CLI exits `0` on success, `1` when a check fails (for `diff`, violations found), and `2` when it cannot run.
- Admin commands fail with 401/403 if the token lacks the `Sinew.Operator` policy; nothing is changed.
- `explain` and `manifest` need a project that builds; they report build errors and exit `2`.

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
