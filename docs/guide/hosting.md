---
title: Hosting
description: How to host Sinew in a .NET generic host, run the messaging host, start a system with an Aspire AppHost and run consumers under Azure Functions.
type: guide
area: operations
verified: 5457b84
---

# Hosting

::: info Status
Built. Tested on .NET 10 and .NET 11 (the Aspire sample is net10.0 only). Verified against: in-process hosts in tests, and the Aspire shop sample on PostgreSQL and Azurite containers on one Windows machine. Not verified: Linux runs of the AppHost, a Functions host, any cloud. Not built: an Aspire hosting package, AWS Lambda hosting, serverless relay or sweeper adapters, and durable local queues between modules. See [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md).
:::

Sinew runs in any .NET generic host. Dispatch needs no hosted service. Messaging adds hosted services (relay, receivers, maintenance) that you configure with `UseHost`. This guide shows how to put those pieces in a host, how to start a multi-service system with .NET Aspire, and how to run consumers under Azure Functions.

## Prerequisites

- A host built with `Host.CreateApplicationBuilder`, `WebApplication.CreateBuilder` or the Functions worker builder.
- `Sinew` referenced by each project that contains handlers. `Sinew.Messaging` plus a store and a transport for messaging (see [packages](/reference/packages)).

## Steps

### 1. Register dispatch and modules

Call `AddSinew()` once, then call the generated `Add{Name}Module()` method of every project that contains handlers. There is no assembly scanning. The module name is the last segment of the assembly name; set `<SinewModuleName>` in the project file when two assemblies would collide (for example `A.Core` and `B.Core`).

A host with several modules is a modular monolith: each project registers its own handlers, and all of them share the process, the container and the dispatcher. Sinew does not give a module its own store and does not block calls between modules. Module isolation is not built; keep it with project references and `[Access]` rules.

### 2. Add messaging and its hosted services

`AddSinewMessaging` registers the outbox, the relay, the consumer host and the maintenance loop. `UseHost` configures them. Each switch below defaults to `true`, so one process can relay, receive and maintain, or you can split the roles across instances.

| `MessagingHostOptions` member | Default | Effect |
|---|---|---|
| `RunRelay` | `true` | Runs the outbox relay in this process |
| `RunReceivers` | `true` | Runs a receiver for every subscription |
| `RunMaintenance` | `true` | Runs the maintenance loop (saga tombstone purge) |
| `RunRecurring` | `false` | Runs the [recurring schedules](/guide/messaging/scheduling#recurring-messages) |
| `ShutdownTimeout` | 25 s | How long a stop waits before it aborts work in progress |
| `MaintenanceInterval` | 1 minute | Time between maintenance runs |

The full list, including receiver restart delays and the backlog sampling interval, is in the [consumer host guide](/guide/messaging/consumer-host). Retention runs as a separate hosted service that `UseRetention()` adds; it needs `UseHost()` ([retention](/guide/messaging/retention)). The default `ShutdownTimeout` is shorter than the 30 seconds the .NET host allows by default, so a stop finishes inside the host's limit. If you raise it, raise `HostOptions.ShutdownTimeout` as well.

### 3. Export telemetry and map health checks

Sinew publishes one `ActivitySource` and one `Meter`, both named `Sinew`. Nothing in Sinew subscribes to them. Add `AddSource("Sinew")` and `AddMeter("Sinew")` to your OpenTelemetry setup, and register the Sinew health checks as described in [observability](/guide/observability#health-checks). The Aspire sample keeps this in a shared ServiceDefaults project.

<<< @/../samples/AspireShop/AspireShop.ServiceDefaults/ServiceDefaultsExtensions.cs#service-defaults{csharp}

### 4. Start a system with an Aspire AppHost

Sinew has no Aspire package. The AppHost of the [Aspire shop sample](/guide/samples/aspire-shop) uses Aspire's own hosting packages: it declares a PostgreSQL container and an Azurite container, then three Sinew services, and passes each service its connection strings. The services read those settings from configuration, so the same code runs outside the AppHost with the settings supplied another way.

<<< @/../samples/AspireShop/AspireShop.AppHost/Program.cs#apphost-infrastructure{csharp}

<<< @/../samples/AspireShop/AspireShop.AppHost/Program.cs#apphost-services{csharp}

![Containers of the Aspire shop sample: three services, one PostgreSQL server with three databases, one Azurite storage emulator and the AppHost that starts them.](/diagrams/09a-aspire-shop-containers.svg)

<DiagramInteractive name="09a-aspire-shop-containers" />

**Reading the diagram.** Boxes are processes or containers. Solid arrows are runtime traffic (HTTP, queue messages or database connections). The dashed arrow means the AppHost starts a resource; it carries no traffic. Read from the shopper on the left through `order-api`, `notifications` and `inventory`, then down to the databases and up to the queues. The point to take away: every service owns its database and every queue has one reader.

| Container | Role | Owner | Data it holds |
|---|---|---|---|
| `order-api` | Orders and the outbox relay | Sample code | `ordersdb` |
| `notifications` | Order saga, batch writer | Sample code | `notificationsdb` |
| `inventory` | Stock, quarantine admin | Sample code | `inventorydb` |
| PostgreSQL | Stores | Container | Three databases, no data volume |
| Azurite | Storage Queues emulator | Container | Four queues, in memory |
| AppHost | Starts everything | Sample code | Nothing |

The trust boundary is the AppHost run: everything inside it is a development container or process. Out of scope: any deployment of the services. The AppHost is not a deployment tool.

### 5. Run consumers under Azure Functions

Under Azure Functions the trigger owns the receiver, so you turn Sinew's receivers off and add the adapter. The [Azure Functions trigger guide](/guide/transports/azure-functions) holds the full explanation, the limits and the settlement rules.

<<< @/../samples/DocSamples/ServiceBus.cs#functions-registration{csharp}

<<< @/../samples/DocSamples/ServiceBus.cs#functions-trigger{csharp}

A worker that scales to zero does not run a relay between invocations, so run the relay in a process that is always up. Only the Service Bus trigger (one message per call, isolated worker) exists. There is no timer-triggered sweeper, no inline flush after commit and no AWS Lambda adapter.

## Expected result

- Dispatch works with no hosted service.
- With `UseHost`, the relay, receivers and maintenance loop start with the host and stop within `ShutdownTimeout`.
- In the Aspire sample, `dotnet run --project samples/AspireShop/AspireShop.AppHost` starts the containers and services and opens the dashboard.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| No messages are sent, the relay never starts | `RunRelay` is `false`, or the process is not running a generic host | Check `UseHost`, and that the process runs the host (`app.Run()`) |
| Two consumers read one subscription | A Functions trigger and a receiver both read the entity | Set `RunReceivers = false` where the trigger delivers messages |
| Sinew metrics are missing in the dashboard | The meter and source are not subscribed | Add `AddMeter("Sinew")` and `AddSource("Sinew")` |
| Generator errors across projects | Two assemblies share a module name | Set `<SinewModuleName>` in one project |

## Limits and security considerations

- The Aspire sample generates a random development message key and storage key per run. Do not reuse that pattern for production keys; see [encryption](/guide/security/encryption) and [Key Vault](/guide/security/key-vault).
- Azurite and the Service Bus emulator are not production brokers. What the emulator covered and where it differs are on the [Azure Service Bus](/guide/transports/azure-service-bus#the-emulator) page.
- Native AOT is verified only for the packages listed under [target frameworks](/introduction/target-frameworks#native-aot-and-trimming).

## Next steps

- [Consumer host](/guide/messaging/consumer-host)
- [Observability](/guide/observability)
- [Aspire shop sample](/guide/samples/aspire-shop) and its [design page](/guide/samples/aspire-shop-design)
- [Azure Functions trigger](/guide/transports/azure-functions)
