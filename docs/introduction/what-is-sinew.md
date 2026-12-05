# What is Sinew?

Sinew is a proposed .NET 10 and .NET 11 framework for sending commands, queries and events, inside one process and between services. It keeps the MediatR programming model (`SendAsync`, `PublishAsync`, handlers, behaviors), wires everything at build time with a source generator, and adds the parts that teams usually rebuild for themselves: access control on every route, a transactional outbox, duplicate handling, sagas, scheduling and per-key ordering on any supported broker.

::: info Status
Stage 1 (the local core) is implemented; the rest is a design under review. Interfaces, package names and numbers on this site are design targets unless [stage status](https://github.com/thomas-tran/sinew/blob/main/docs/engineering/stages.md) says they are built and measured. Measured results so far, including a target that is met only without behaviors, are on that page. Targets are written as targets, for example "design target: ≤ 50 ns added per local dispatch".
:::

## The problem it addresses

Most .NET services we look after use MediatR for in-process commands and queries, and a second library, or hand-written code, to publish messages to Azure Service Bus, RabbitMQ or Kafka. That arrangement has six recurring costs:

| Problem | What it means in practice |
|---|---|
| Licensing | MediatR 13.0.0 (July 2025) and later are dual-licensed: RPL-1.5 or commercial. Most companies need the commercial licence or must freeze on 12.5.0, the last Apache-2.0 release. MassTransit v9 is also commercial, and v8 support ends on 31 December 2026 |
| Runtime cost and AOT | Assembly scanning and reflection-built wrappers do not suit Native AOT or trimming |
| No access control | Any code that can resolve `ISender` can call any handler. Nothing records which commands are reachable from HTTP, a broker or an AI agent |
| Two stacks | In-process dispatch and messaging have separate pipelines, error handling and telemetry |
| Broker lock-in | Moving from Service Bus to RabbitMQ or Kafka means rewriting publish, consume, retry and dedupe code |
| Peak traffic solved per team | Outbox throughput, duplicate handling, hot keys, overload shedding and sagas get rebuilt by each team, usually after an incident |

Sinew answers these with one framework in three layers that a service opts into.

## Three layers

1. **Core.** Source-generated, allocation-free in-process dispatch with a MediatR-like API, plus an admission stage that protects the service under overload. This is all most handlers need.
2. **Policy.** Every route has an access level. Routes are internal until you bind them to HTTP, a transport or an MCP tool, and a bound route without `[Access]` fails the build. The dispatcher enforces the policy at runtime, and a manifest of routes, access levels, schemas and bindings is diffed in CI on every pull request.
3. **Messaging.** A transactional outbox, pluggable duplicate handling (inbox table, offset checkpoint, or idempotent handler), lightweight sagas, scheduling, error policies and per-key ordering. Transports and stores are thin adapters chosen in configuration, and the framework fills the gaps in what each broker does natively, so behaviour does not change when the broker does.

Feature developers write a message record and a handler. Platform engineers choose the store, transports and scale tier. Neither has to understand the other's layer to do their job.

## What it looks like

A query and its handler are two small types. There is no registration code:

```csharp
public sealed record GetProduct(string Sku) : IQuery<ProductDto>;

public sealed class GetProductHandler(CatalogDb db) : IQueryHandler<GetProduct, ProductDto>
{
    public async ValueTask<ProductDto> HandleAsync(GetProduct query, CancellationToken ct) =>
        await db.Products
            .Where(p => p.Sku == query.Sku)
            .Select(p => new ProductDto(p.Sku, p.Name, p.Price))
            .SingleAsync(ct);
}

// Program.cs
builder.Services.AddSinew();

// Anywhere
public sealed class ProductPage(IDispatcher dispatcher)
{
    public ValueTask<ProductDto> Load(string sku, CancellationToken ct) =>
        dispatcher.SendAsync(new GetProduct(sku), ct);
}
```

Publishing an event that another service consumes looks the same. The difference is in the message declaration, not the calling code:

```csharp
[Access(Policy = "Orders.Place")]
[Transactional, Idempotent]
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;

[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(
    [property: OrderingKey] Guid OrderId,
    Guid CustomerId,
    IReadOnlyList<OrderLine> Lines,
    decimal Total) : IIntegrationEvent;
```

Inside the `PlaceOrder` handler, `dispatcher.PublishAsync(new OrderPlaced(...), ct)` writes an outbox row in the same database transaction as the order. After commit, the relay sends it to whichever transport the `orders.*` route points at, for example Kafka. The Inventory service handles it with an ordinary `IEventHandler<OrderPlaced>`, and the framework commits the stock change together with a duplicate-detection record so a redelivered message never reserves stock twice.

The [getting started walk-through](/introduction/getting-started) builds this end to end.

## Design goals

| Goal | How the design meets it |
|---|---|
| Replace MediatR | Same mental model, plus `Sinew.Compat.MediatR` for a package-swap migration ([from MediatR](/introduction/from-mediatr)) |
| Easy in most use cases | Two files per use case, no registration code, safe defaults, analyzers with code fixes, one configuration section |
| High performance | Compile-time wiring, zero-allocation local path, batched and sharded durable path, Native AOT |
| Security | Default-internal routes, explicit caller identity (including AI agents), manifest diff gate, allowlisted wire contracts |
| Pluggable transports and stores | Transport and store interfaces with a capability model and a conformance kit every adapter must pass |
| .NET 10 and .NET 11 | Every package multi-targets `net10.0` and `net11.0` with the same public API ([target frameworks](/introduction/target-frameworks)) |
| Hyperscale | Scale tiers chosen in configuration: CDC relay, offset-checkpoint dedupe, key-parallel consumers, admission control, cells |

Selected non-functional targets from the architecture:

| Quality | Design target |
|---|---|
| Local dispatch overhead | ≤ 50 ns added, 0 B allocated, for a warmed internal route with no behaviors |
| Durable latency (p99, healthy) | ≤ 250 ms producer commit to consumer commit at T2; ≤ 1 s at T3 with CDC on PostgreSQL or Cosmos DB |
| Recovery (single region) | Recovery point 0 for committed messages; relay and consumers resume within 1 minute |
| Compatibility | Every release reads the previous major version's messages; rolling upgrades without draining queues |
| Security | No bound route without a declared access level; every access widening reviewed |

## What Sinew is not

Being clear about scope saves a wrong adoption decision.

- **Not a stream processor.** Windowed joins and aggregations belong in Flink or Kafka Streams. Sinew consumes and produces streams; it does not compute over them.
- **Not an event store.** There is no event sourcing. If you need it on PostgreSQL today, Wolverine with Marten is the better choice.
- **Not a long-running workflow engine.** Sagas cover short, compensating flows such as checkout. Processes that run for days, need human approval or branch heavily go to Temporal, Durable Task or Dapr Workflow through the [workflow integrations](/guide/workflows).
- **Not an actor runtime.** Millions of stateful entities with in-memory state are an Orleans problem.
- **Not a sidecar or service mesh.** It runs in your process. It can use Dapr as a transport when you need Dapr's broker breadth or polyglot services.
- **Not exactly-once delivery.** No network system delivers exactly once. Sinew promises effectively-once processing: at-least-once delivery with every effect applied once ([idempotency](/guide/durability/idempotency)).

## Who uses which part

| Role | Writes | Reads first |
|---|---|---|
| Feature developer | Message records, handlers, occasionally a saga | [Getting started](/introduction/getting-started), [concepts](/introduction/concepts), [handlers](/guide/handlers/) |
| Platform engineer | `Sinew` configuration, transports, stores, scale tier | [Configuration](/guide/configuration), [transports](/guide/transports/), [stores](/guide/stores/) |
| Reviewer or security engineer | Manifest diffs in pull requests | [Access](/guide/security/access), [manifest](/guide/security/manifest) |
| Architect | Adoption decision | [Choosing Sinew](/introduction/choosing), [design overview](/design/) |

## How the pieces fit

The [component architecture diagram](/diagrams/01-component-architecture.html) shows the building blocks:

- **Feature code**: message records, handlers and sagas.
- **Source generator**: finds handlers at build time, writes the code that calls them, registers everything in DI, checks for mistakes and embeds the contract manifest.
- **Manifest and CI gate**: fails a pull request that widens access or breaks a message schema without approval. The host checks the same manifest at startup.
- **Entry adapters**: ASP.NET Core endpoints, the consumer host, background jobs and MCP tools. Each establishes who the caller is.
- **Dispatcher core**: runs the fixed pipeline (telemetry, admission, access, rate limit, validation, resource authorization, behaviors, unit of work, handler).
- **Message store**: outbox, inbox or offset checkpoints, idempotency receipts, saga state and quarantine in the service's own database.
- **Relay**: moves committed outbox rows to the transport, signalled after commit at low scale or by tailing the change log (CDC) at high scale.
- **Transport SPI**: the plug-in boundary for Azure Service Bus, RabbitMQ, Kafka, Event Hubs, MQTT, Dapr, database queues, in-memory and durable-local.

## Related

- [Getting started](/introduction/getting-started)
- [Concepts](/introduction/concepts)
- [Choosing Sinew](/introduction/choosing)
- [Migrating from MediatR](/introduction/from-mediatr)
- [Migrating from Wolverine, MassTransit or NServiceBus](/introduction/from-wolverine)
- [Technical design overview](/design/)
