---
title: Configuration design
description: The designed Sinew configuration section, scale tiers, route and error options. None of it is built; the built options are in the configuration reference.
type: design
area: operations
verified: 3a2d6c4
---

# Configuration design

::: warning Design target, not built
Nothing on this page exists in the code. Sinew has no `Sinew` configuration section, no `ScaleTier`, no `Relay.Mode`, `Dedupe`, `Admission`, `Telemetry`, `Consumers` or `Startup` keys, no `o.Errors`, `o.Tenancy`, `o.Topics`, `o.Ordering`, `o.Behaviors` or `o.Propagate` options, and no Kafka, Cosmos DB, DynamoDB, MongoDB, SQLite, Event Hubs, Amazon, Google, MQTT or Dapr provider. Every option that is set today is set in code and is listed in the [configuration reference](/reference/configuration); the guide is [Configuration](/guide/configuration). This text was moved here from the guide so the design is kept. Names and defaults below are intent and may change.
:::

The design is one entry point, `AddSinew`, and one configuration section, `Sinew`. Feature code never configures infrastructure: the store, transports, routes and scale tier live in `Program.cs` or `appsettings.json`, and changing them does not touch handlers or messages. The page covers both styles, every top-level option and its default, how environments override settings, and the errors the host reports at startup.

## Quick start

With no `Sinew` section the host runs local dispatch only: no store, no transports, scale tier `T1`. Publishing an `IIntegrationEvent` or sending a remote command in that state is a startup error, because there is nowhere to stage the message; the built checks are in [Startup validation](/guide/configuration#startup-validation).

A service that publishes and consumes messages adds a store, at least one transport and routes. The Orders service:

```json
{
  "ConnectionStrings": {
    "Orders": "Host=orders-db;Database=orders;Username=orders_app",
    "Kafka": "kafka-1:9092,kafka-2:9092",
    "ServiceBus": "Endpoint=sb://shop-prod.servicebus.windows.net/"
  },
  "Sinew": {
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" },
    "Transports": {
      "events":   { "Provider": "Kafka",           "ConnectionStringName": "Kafka" },
      "commands": { "Provider": "AzureServiceBus", "ConnectionStringName": "ServiceBus" }
    },
    "Routes": {
      "orders.*":    "events",
      "inventory.*": "events",
      "payments.*":  "commands"
    },
    "ScaleTier": "T2"
  }
}
```

`OrderPlaced` has the wire name `orders.order-placed`, so it matches `orders.*` and goes to Kafka. `AuthorizePayment` is named `payments.authorize-payment`, so it goes to Service Bus. The handler code is the same either way.

## Code or appsettings

Everything in the `Sinew` section can also be written in code. Some options exist only in code, because they reference types or lambdas.

### Which to use

| Put it in | When | E-commerce example |
|---|---|---|
| `appsettings.json` | The value changes between environments, or operators need to change it without a build | Store provider and connection, transport providers, `ScaleTier`, relay batch size |
| Code | The value is part of the service's design and should be reviewed with the code | Ordering rules, error policies, topic patterns, behaviors, recurring schedules |

### Precedence

`AddSinew` binds the `Sinew` section first, then runs your delegate. A value set in code therefore wins over the same value from configuration. If you set `o.ScaleTier = ScaleTier.T2` in code, an environment variable cannot raise it to `T3`. Keep environment-dependent values out of the delegate.

::: tip
A common split: routes and transports in `appsettings.json` so a developer laptop can swap Kafka for the in-memory transport, and everything that describes behaviour (ordering, errors, behaviors) in code.
:::

### Build-time options

A few options are read by the source generator from your source code, not at runtime, because they change the code it emits:

- `o.Behaviors.Add(typeof(...), order: ...)`: the type and order must be compile-time constants.
- `o.Ordering.ByMessage<T>(e => e.Property)`: the lambda must be a simple property access, so the generator can emit an accessor without reflection.

If the generator cannot read one of these (for example, the behavior type comes from a variable), the build fails with an error that points at the call. These options cannot come from `appsettings.json`.

## Top-level options

Each row is a top-level key under `Sinew` or a member of the options object in code.

| Option | Code | Default | What it does |
|---|---|---|---|
| `Store` | `o.UsePostgreSql(...)` and others | None (local dispatch only) | Message store for the outbox, inbox, idempotency receipts, saga state and quarantine |
| `Transports` | `o.AddTransport(name, t => ...)` | None | Named broker connections |
| `Routes` | `o.Route(pattern).To(name)` | None | Maps message-name patterns to transports |
| `ScaleTier` | `o.ScaleTier` | `T1` | Turns on a set of high-volume features |
| `Relay` | `o.Relay` | `Mode`: `Signal` (T1–T2), `Cdc` (T3–T4); `BatchSize`: 100 | How committed outbox rows reach the transport |
| `Dedupe` | `o.Dedupe` | `Default`: `Inbox` (T1–T2), `OffsetCheckpoint` on ordered logs at T3–T4; `RetentionDays`: 7 | Consumer duplicate handling |
| `Idempotency` | `o.Idempotency` | `DefaultWindow`: `24:00:00` | How long API idempotency receipts are kept |
| `Admission` | `o.Admission` | `Enabled`: `false` at T1–T2, `true` at T3–T4 | Adaptive concurrency and priority shedding. Deadline checks run whether it is on or not |
| `Telemetry` | `o.Telemetry` | `SampleRatio`: 1.0 (T1–T2), 0.1 (T3–T4) | Trace sampling per route |
| `Serialization` | `o.Serialization` | `Codec`: `Json`; `MaxDepth`: 64 | Default codec and deserialization limits |
| `Consumers` | `o.Consumers` | `MaxConcurrency`: 2 × processor count; `DefaultTimeout`: none | Defaults for every consumer listener |
| `Startup` | `o.Startup` | `FailOnWarnings`: `false` | Whether startup warnings stop the host |
| Topics | `o.Topics.Allow(...)` | No patterns (topic publish rejected) | Allowed topic patterns |
| Ordering | `o.Ordering.ByMessage<T>(...)` | No global rules | Ordering keys beyond `[OrderingKey]` |
| Errors | `o.Errors.For<T>()`, `o.Errors.Listener(...)` | Durable routes: `ThenSchedule(5, Backoff.Exponential(1 s).WithJitter())`, then `Quarantine()`. Local routes: exceptions propagate | Error policies |
| Behaviors | `o.Behaviors.Add(...)` | None | Global behaviors |
| Recurring | `o.Recurring<T>(...)` | None | Cron-scheduled messages |
| Tenancy | `o.Tenancy(t => ...)` | Single tenant | Tenant resolution and isolation |
| Propagate | `o.Propagate.Headers(...)` | W3C trace context and baggage only | Allowlisted headers copied to outgoing messages |

### Store

```json
"Store": { "Provider": "PostgreSql", "ConnectionStringName": "Orders" }
```

Providers: `SqlServer`, `PostgreSql`, `EntityFrameworkCore`, `CosmosDb`, `DynamoDb`, `MongoDb`, `Sqlite`, `InMemory`. Each provider is a NuGet package (`Sinew.Store.PostgreSql` and so on) that must be referenced at build time. There is no runtime assembly loading, so naming a provider whose package is not referenced is a startup error.

`EntityFrameworkCore` needs a `DbContext` type and is configured in code: `o.UseEntityFrameworkCore<OrdersDbContext>()`. See [stores](/guide/stores/) for how each store scopes the outbox transaction.

### Transports and routes

```json
"Transports": {
  "events": { "Provider": "Kafka", "ConnectionStringName": "Kafka" }
},
"Routes": { "orders.*": "events" }
```

The transport name (`events`) is yours to choose. Routes map `[Message]` name patterns to it. When two patterns match, the more specific one wins: `orders.order-placed` beats `orders.*`. A message whose name matches no route is either delivered through the durable-local transport (integration events with handlers in this service) or rejected at startup (remote commands). Route options that need code, such as `.Sharded(16)`, `.Ordered()` and `.OnPoison(...)`, are covered in [routing](/guide/messaging/routing) and [partitioning](/guide/messaging/partitioning).

Transport providers: `AzureServiceBus`, `EventHubs`, `RabbitMq`, `Kafka`, `AmazonSqs`, `GooglePubSub`, `Mqtt`, `Dapr`, `PostgreSqlQueue`, `SqlServerQueue`, `InMemory`, `DurableLocal`. Provider names are matched case-insensitively.

### ScaleTier

| Tier | Turns on |
|---|---|
| `T1` | Signal relay with sweeper, inbox dedupe, JSON |
| `T2` | Partitioned outbox, sharded relays, batch consumers |
| `T3` | CDC relay, offset-checkpoint dedupe on ordered logs, key-parallel consumers, admission, sampled tracing |
| `T4` | T3 plus cells, compact envelope, claim check by default |

The tier sets defaults. An explicit value always wins: `"ScaleTier": "T3"` with `"Relay": { "Mode": "Signal" }` runs T3 with a signal relay. See [scale tiers](/guide/hyperscale/scale-tiers).

### Relay, Dedupe, Idempotency

```json
"Relay":       { "Mode": "Signal", "BatchSize": 100 },
"Dedupe":      { "Default": "Inbox", "RetentionDays": 7 },
"Idempotency": { "DefaultWindow": "24:00:00" }
```

- `Relay.Mode`: `Signal` or `Cdc`. `Cdc` needs a store that supports it; see [CDC relay](/guide/hyperscale/cdc-relay).
- `Dedupe.Default` applies to every consumer that does not declare `[Dedupe(...)]`. `RetentionDays` must cover the broker's redelivery and replay horizon. The host warns at startup when it does not (for example, Kafka retention of 14 days with 7 days of dedupe records).
- `Idempotency.DefaultWindow` applies to `[Idempotent]` commands without their own `Window`. See [idempotency](/guide/durability/idempotency).

### Admission and Telemetry

```json
"Admission": { "Enabled": true },
"Telemetry": { "SampleRatio": 0.1 }
```

Admission adds an adaptive concurrency limit and priority shedding to every route; see [admission](/guide/hyperscale/admission). `SampleRatio` is the fraction of dispatches that record a trace when a listener is attached; see [observability](/guide/observability).

### Serialization and Consumers

```json
"Serialization": { "Codec": "Json", "MaxDepth": 64 },
"Consumers":     { "MaxConcurrency": 32, "DefaultTimeout": "00:01:00" }
```

`Serialization` is described on the [messages page](/guide/messages#configuration). `Consumers.MaxConcurrency` caps concurrent handler executions per listener. `Consumers.DefaultTimeout` applies to message handlers that have no `[Timeout]`; with no value, a handler runs until it completes or the transport's lease is lost.

## Environment overrides

The section binds through the standard .NET configuration system, so every provider works: `appsettings.{Environment}.json`, environment variables, user secrets, Azure App Configuration, Key Vault.

A developer laptop with no brokers:

```json
// appsettings.Development.json
{
  "Sinew": {
    "Store": { "Provider": "Sqlite", "ConnectionStringName": "Local" },
    "Transports": {
      "events":   { "Provider": "InMemory" },
      "commands": { "Provider": "InMemory" }
    }
  }
}
```

A production override through environment variables (double underscore separates levels):

```bash
Sinew__ScaleTier=T3
Sinew__Relay__BatchSize=500
Sinew__Transports__commands__Provider=RabbitMq
Sinew__Transports__commands__ConnectionStringName=RabbitOnPrem
```

Route patterns contain characters that some shells and orchestrators reject in variable names. Override routes in a JSON file per environment rather than through environment variables.

::: warning
Never put credentials in the `Sinew` section. It holds connection string **names**; the values come from `ConnectionStrings`, which you can source from Key Vault, user secrets or your orchestrator. Identity-based connections (managed identity, workload identity) are covered on each [transport page](/guide/transports/).
:::
