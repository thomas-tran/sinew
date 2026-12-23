# Sinew architecture

> **Historical document.** Written during the design phase and not kept in step with the code. Interfaces, package names and numbers here are design targets; many are not built or differ (for example there is no `Sinew.AI`, Kafka, RabbitMQ or Aspire package). The code, the accepted ADRs and `docs/engineering/stages.md` are the source of truth. Do not copy a signature from this file.


Version 0.3 · 5 December 2026 · Status: proposal for review · Supersedes v0.2

Sinew (formerly IntentDispatch) is the chosen name, subject to a trademark search. Interfaces, numbers and package names in this document are design targets to validate during implementation. No performance or reliability results are claimed here.

All examples use one running scenario: an **e-commerce platform** (catalog, cart, orders, inventory, payments, shipping) sized for peak-sale traffic. Section 3 describes it.

**Diagrams** (open in a browser; each supports pan, zoom, search and light/dark themes):

| # | Diagram | Shows |
|---|---|---|
| 1 | [Component architecture](diagrams/01-component-architecture.html) | The building blocks and how they connect |
| 2a | [Place order: request transaction](diagrams/02a-request-transaction-sequence.html) | `POST /orders` committing the order and its `OrderPlaced` event together |
| 2b | [Place order: relay and inventory consume](diagrams/02b-relay-consume-sequence.html) | The relay producing to Kafka and Inventory reserving stock exactly once |
| 3 | [Developer path](diagrams/03-developer-workflow.html) | What a developer writes and what the framework does |
| 4 | [Message lifecycle](diagrams/04-message-lifecycle.html) | The states every durable message moves through |
| 5 | [Flash-sale order path](diagrams/05-high-throughput-dataflow.html) | How the durable path scales out at peak |
| 6 | [Checkout saga](diagrams/06-checkout-saga-lifecycle.html) | Order states from placed to shipped, with compensation |
| 7 | [Partitioned sequential processing](diagrams/07-partitioned-sequential-processing.html) | Per-order ordering across shards, leases, keyed lanes and parked keys |
| 8 | [Delivery pipeline](diagrams/08-delivery-pipeline.html) | Pull request gates, nightly suites and release to NuGet (see the implementation plan) |

Diagram 6 leaves out the Placed → Cancelled (out of stock) transition to stay legible; section 7.8 lists every transition.

---

## 1. Context, problem and solution

### Context

Most of our .NET services use MediatR to send commands and queries inside the process, and a separate library (or hand-written code) to publish messages to Azure Service Bus. Some teams run RabbitMQ on-premises or Kafka for high-volume streams. The e-commerce platform has to absorb peak-sale traffic many times its normal load.

### Problem

- **Licensing.**
  - From 13.0.0 (July 2025), MediatR is dual-licensed: RPL-1.5 or a commercial licence.
  - RPL-1.5 requires releasing your own source, so most companies need the commercial licence.
  - A free Community tier covers organisations under US$5M revenue.
  - Otherwise, the choice is to pay or to freeze on 12.5.0, the last Apache-2.0 release.
  - The licence key check only logs warnings and never blocks, so non-compliance surfaces in an audit, not in production.
  - MassTransit, the usual messaging alternative, follows the same path: v9 is commercial, and v8 (Apache-2.0) support ends on 31 December 2026.
- **Runtime cost and AOT.** MediatR registers handlers by scanning assemblies and builds wrappers with reflection. It does not suit Native AOT or trimming.
- **No access control.** Any code that can resolve `ISender` can call any handler. Nothing records which commands are reachable from HTTP, a broker or an AI agent, so exposing a command is invisible in code review.
- **Two stacks.** In-process dispatch and messaging are separate libraries with separate pipelines, error handling and telemetry.
- **Broker lock-in.** Moving a service from Service Bus to RabbitMQ or Kafka means rewriting publish, consume, retry and dedupe code.
- **Peak traffic is solved per team.** Outbox throughput, duplicate handling, hot keys, overload shedding and checkout sagas are rebuilt by each team, usually after an incident.
- **Alternatives solve part of it.** Mediator and DispatchR are fast but local-only. Wolverine, MassTransit and NServiceBus handle messaging but bring their own conventions, runtime code generation or commercial licences. Dapr adds a sidecar. None produces a reviewable record of who can call what.

### Solution

One framework with three layers that a service opts into:

1. **Core**: source-generated, allocation-free in-process dispatch with a MediatR-like API, plus admission control for overload.
2. **Policy**: every route has an access level, enforced by the dispatcher and recorded in a manifest that CI diffs on every pull request.
3. **Messaging**: a transactional outbox, pluggable duplicate handling and lightweight sagas that give the same guarantees on any transport. Transports and stores are thin adapters chosen in configuration, and the high-volume path scales with data partitions.

Feature developers write a message record and a handler. Platform engineers choose the store, transport and scale tier. Neither has to understand the other's layer to do their job.

## 2. Requirements

| # | Requirement | How the design meets it |
|---|---|---|
| R1 | Replace MediatR | Same mental model (`SendAsync`, `PublishAsync`, handlers, behaviors) plus a compatibility package for a package-swap migration (section 16) |
| R2 | Easy for developers in most use cases | Two files per use case, no registration code, safe defaults, build-time analyzers with code fixes, one config section (section 6) |
| R3 | High performance | Compile-time wiring, zero-allocation local path, batched and sharded durable path, Native AOT (section 8) |
| R4 | Security | Default-internal routes, explicit caller identity (including AI agents), manifest diff gate, allowlisted wire contracts (section 10) |
| R5 | Pluggable transports and stores | Transport and store interfaces with a capability model; the framework fills gaps so behaviour does not change between Service Bus, RabbitMQ, Kafka or a NoSQL store (sections 7.5, 7.6) |
| R6 | .NET 10 and .NET 11 | Every package multi-targets `net10.0` and `net11.0` with the same public API, and both pass the same tests, including Native AOT. Uses System.Text.Json source generation, `Microsoft.Extensions.Validation` (behind an adapter), `Microsoft.Extensions.Resilience` and `Microsoft.Extensions.AI`. .NET 11 improvements are used internally only (section 14.1) |
| R7 | Hyperscale | Scale tiers chosen by configuration: CDC relay, offset-checkpoint dedupe, key-parallel consumers, admission control, cells and multi-region (section 8) |
| R8 | Microservices, IoT and AI workloads | Sagas, Aspire integration, MQTT and Event Hubs adapters, edge store-and-forward, AI agent tools with access policy (section 9) |

### 2.1 Non-functional requirements

| Quality | Target |
|---|---|
| Availability | The local path adds no network dependency. Messaging depends only on the service's own store and broker; relay or consumer outages delay messages but never lose committed ones |
| Latency | Local dispatch ≤ 50 ns added. Durable p99, producer commit to consumer commit, when healthy: ≤ 250 ms at T2; ≤ 1 s at T3 with CDC on PostgreSQL or Cosmos DB. SQL Server CDC adds 5–20 s, so SQL Server services that need sub-second delivery at T3 keep partitioned signal relays |
| Throughput | Per scale tier (section 8.2); scales linearly with partitions and instances |
| Recovery | Single region: recovery point 0 for committed messages; relay and consumers resume within 1 minute. Multi-region: recovery point equals replication lag (section 8.6) |
| Compatibility | Every release reads the previous major version's messages; rolling upgrades without draining queues |
| Security | No bound route without a declared access level; every access widening reviewed |
| Operability | Every failure mode has a metric and a runbook entry (sections 11, 12) |
| Cost | No licence fee; infrastructure cost is dominated by brokers and databases, not the framework |

**Constraints:** .NET 10 and .NET 11 (contracts also on .NET Standard 2.0); a platform team of 3–4 engineers (section 18.2); must coexist with MediatR during migration.

## 3. Reference scenario: e-commerce platform

| Service | Owns | Store | Messaging |
|---|---|---|---|
| Catalog | Products, prices | PostgreSQL + search index | Publishes `PriceChanged` (high volume) |
| Cart | Carts | Cosmos DB | In-process queries and commands only |
| Orders | Orders, checkout saga | PostgreSQL, sharded by customer | `POST /orders`; publishes `OrderPlaced`, `OrderConfirmed`, `OrderCancelled`; sends `AuthorizePayment`, `VoidPayment`, `ReleaseStock` |
| Inventory | Stock per SKU | PostgreSQL, sharded by SKU | Consumes `OrderPlaced`, `ReleaseStock`; publishes `StockReserved`, `StockReservationFailed`, `StockReleased` |
| Payments | Authorizations | SQL Server | Consumes `AuthorizePayment`, `VoidPayment`; publishes `PaymentAuthorized`, `PaymentDeclined` |
| Shipping | Shipments | Cosmos DB | Consumes `OrderConfirmed`; publishes `OrderShipped` |
| Storefront | Pages, clickstream | — | Publishes `ProductViewed` (best effort) |
| Support assistant | AI agent | — | Calls `GetOrderStatus` as a governed tool |

**Message catalog**

| Message | Kind | From → To | Transport | Delivery |
|---|---|---|---|---|
| `GetProduct` | Query | Storefront → Catalog | In-process | Local |
| `PlaceOrder` | Command | Shopper app → Orders | `POST /orders` | Local, transactional, idempotent |
| `OrderPlaced` | Integration event | Orders → Inventory, checkout saga | Kafka `orders`, key `OrderId` | Durable |
| `StockReserved` / `StockReservationFailed` / `StockReleased` | Integration events | Inventory → checkout saga | Kafka `inventory` | Durable |
| `AuthorizePayment` | Remote command | Checkout saga → Payments | Service Bus queue | Durable, one consumer |
| `PaymentAuthorized` / `PaymentDeclined` | Integration events | Payments → checkout saga | Service Bus topic | Durable |
| `ReleaseStock` | Remote command | Checkout saga → Inventory | Kafka `inventory-commands` | Durable, one consumer |
| `VoidPayment` | Remote command | Checkout saga → Payments | Service Bus queue | Durable, one consumer |
| `OrderConfirmed` / `OrderCancelled` / `OrderShipped` | Integration events | Orders, Shipping → others | Kafka `orders` | Durable |
| `PriceChanged` | Integration event | Catalog → search indexer | Kafka, key `Sku` | Durable, batch consumer |
| `ProductViewed` | Integration event | Storefront → analytics | Kafka | Best effort |
| `GetOrderStatus` | Query, agent-callable | Support assistant → Orders | MCP tool | Local |

Kafka carries the high-volume event streams and Service Bus carries payment commands. Both run in the same service at once, chosen per route in configuration.

## 4. Architecture overview

See [diagram 1](diagrams/01-component-architecture.html).

- **Feature code** is what product teams write: message records, handlers and sagas.
- **Source generator** runs during build. It finds handlers, writes the code that calls them, registers everything in DI, and checks for mistakes. It also embeds a contract manifest (routes, access levels, schemas) in the assembly.
- **Manifest and CI gate** extracts that manifest after build, merges it with the host's bindings, and fails the pull request if a route becomes more exposed, or a message schema breaks compatibility, without approval. The host checks the same manifest at startup.
- **Entry adapters** turn outside input into a dispatch: ASP.NET Core endpoints, the message consumer host, background jobs and MCP tools for AI agents. Each one establishes who the caller is.
- **Dispatcher core** runs the pipeline: admission (overload protection), access check, validation, behaviors, then the handler, all inside one unit of work when the route is transactional.
- **Message store** holds the outbox, inbox or offset checkpoints, idempotency receipts, saga state and quarantine in the service's own database, so messages commit atomically with business data.
- **Relay** moves committed outbox rows to the transport. At low and medium scale it is signalled after each commit with a recovery sweeper; at high scale it tails the database's change log (CDC) instead.
- **Transport SPI** is the plug-in boundary. Each adapter (Azure Service Bus, Event Hubs, RabbitMQ, Kafka, Amazon SQS/SNS, Google Pub/Sub, database queues, Dapr, in-memory, durable-local; MQTT deferred) declares what its broker can do natively; the framework makes up the difference.

## 5. Concepts

Feature developers need seven concepts:

| Concept | Plain meaning | In code |
|---|---|---|
| Message | A request to do something or a fact that happened | `ICommand<T>`, `IQuery<T>`, `IEvent`, `IIntegrationEvent`, `IStreamQuery<T>` |
| Handler | The class that does the work for a message | `ICommandHandler<,>`, `IQueryHandler<,>`, `IEventHandler<>` |
| Dispatcher | What you call to send a message | `IDispatcher.SendAsync`, `PublishAsync`, `StreamAsync` |
| Access | Who may call a route | Internal by default; `[Access(...)]` when exposed |
| Binding | Where a route is reachable from | `app.MapCommand<T>(...)`, a transport route, or an MCP tool |
| Behavior | Code that runs around many handlers (logging, caching, auditing) | `IBehavior<TMessage, TResult>` |
| Saga | A multi-step business process across services, with compensation | `Saga<TState>` |

Platform engineers add five more: **transport** (the broker adapter), **message store** (outbox, inbox, receipts, saga state, quarantine), **relay** (moves committed messages to the transport), **scale tier** (which high-volume features are on) and **manifest** (the reviewable list of routes, access, schemas and bindings).

`IEvent` stays inside the process. `IIntegrationEvent` crosses process boundaries through the outbox. A command with a stable `[Message]` name and no local handler is a **remote command**: `SendAsync` stages it in the outbox for the one service that owns it.

## 6. Developer experience

### 6.1 Design rules for simplicity

1. **Two files per use case.** A message and a handler. No registration, no profile classes, no assembly scanning.
2. **Safe defaults.** Routes are internal until bound. Commands are transactional when the platform enables it. Integration events always go through the outbox.
3. **Familiar names.** `SendAsync`, `PublishAsync`, `HandleAsync`, behaviors. A MediatR user can read the code on day one.
4. **Mistakes fail the build, not production.** Analyzers catch missing handlers, exposed routes without access rules, unstable event names and sagas that do I/O, and offer a one-click fix.
5. **One place for infrastructure.** Store, transports and scale tier live in one `Sinew` configuration section. Switching brokers or tiers does not touch feature code.
6. **Progressive disclosure.** Sagas, ordering keys, batch handlers, admission priorities and error policies are opt-in and never required for the common case.

### 6.2 Three levels

| Level | Share of use cases (target) | What the developer writes | E-commerce example |
|---|---|---|---|
| 1. In-process | ~80% | Message + handler. Inject `IDispatcher`, call `SendAsync` | `GetProduct`, `AddToCart` |
| 2. Exposed or integrated | ~15% | Level 1 plus `[Access]`, `MapCommand`, or `IIntegrationEvent` | `PlaceOrder`, `OrderPlaced`, Inventory's consumer |
| 3. Advanced | ~5% | Sagas, admission priorities, ordering keys, batch handlers, error policies | Checkout saga, flash-sale admission, price indexing |

The [developer path diagram](diagrams/03-developer-workflow.html) shows the flow.

### 6.3 Level 1: product page query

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

// Program.cs: generated; finds modules in referenced projects at compile time
builder.Services.AddSinew();

// Anywhere
public sealed class ProductPage(IDispatcher dispatcher)
{
    public ValueTask<ProductDto> Load(string sku, CancellationToken ct) =>
        dispatcher.SendAsync(new GetProduct(sku), ct);
}
```

### 6.4 Level 2: place an order and reserve stock

See [diagram 2a](diagrams/02a-request-transaction-sequence.html) and [diagram 2b](diagrams/02b-relay-consume-sequence.html).

**Orders service**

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

public sealed class PlaceOrderHandler(OrdersDb db, ICartReader carts, ICallerContext caller, IDispatcher dispatcher)
    : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public async ValueTask<OrderReceipt> HandleAsync(PlaceOrder cmd, CancellationToken ct)
    {
        var cart  = await carts.GetAsync(cmd.CartId, ct);
        var order = Order.Create(caller.UserId, cart.Lines, cmd.ShipTo);
        db.Orders.Add(order);

        // Staged in the outbox; commits with the order and is sent after commit
        await dispatcher.PublishAsync(new OrderPlaced(order.Id, order.CustomerId, order.Lines, order.Total), ct);

        return new OrderReceipt(order.Id);
    }
}

// Program.cs
app.MapCommand<PlaceOrder>("/orders");   // POST; 200 with the receipt; ProblemDetails on failure
```

The handler never calls `SaveChangesAsync`. The unit-of-work stage saves and commits the order, the idempotency receipt and the outbox row together after the handler returns. A shopper app that retries `POST /orders` with the same `Idempotency-Key` gets the original receipt, not a second order.

**Inventory service**

```csharp
public sealed class ReserveStock(InventoryDb db, IUnitOfWork uow, IDispatcher dispatcher)
    : IEventHandler<OrderPlaced>
{
    public async ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        await using var savepoint = await uow.SavepointAsync(ct);

        foreach (var line in evt.Lines)
        {
            // Conditional update: no read-modify-write race, even on a hot SKU
            var updated = await db.Stock
                .Where(s => s.Sku == line.Sku && s.Available >= line.Quantity)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Available, x => x.Available - line.Quantity), ct);

            if (updated == 0)
            {
                await savepoint.RollbackAsync(ct);   // undo earlier lines, keep the transaction
                await dispatcher.PublishAsync(new StockReservationFailed(evt.OrderId, line.Sku), ct);
                return;
            }
        }

        await dispatcher.PublishAsync(new StockReserved(evt.OrderId), ct);
    }
}
```

The handler uses the same interface as a local event. The framework commits the stock changes, the outgoing event and the duplicate-detection record (an inbox row or a Kafka offset checkpoint) in one transaction, so a redelivered `OrderPlaced` never reserves stock twice.

### 6.5 Choosing transports (platform engineer)

```json
{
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
    "ScaleTier": "T3"
  }
}
```

Changing a provider (for example `"AzureServiceBus"` to `"RabbitMq"` for an on-premises store; provider names are case-insensitive) is the whole migration for feature code. At startup the host checks that each transport can satisfy every route's needs (for example, ordering by `OrderId`) and refuses to start with a clear message if it cannot. The same can be written in code with `o.UsePostgreSql(...)`, `o.AddTransport("events", t => t.UseKafka(...))`, `o.Route("orders.*").To("events")`.

Adapters are NuGet packages referenced at build time. There is no runtime assembly loading, which keeps Native AOT and trimming working.

### 6.6 Level 3 examples

**Checkout saga** ([diagram 6](diagrams/06-checkout-saga-lifecycle.html)). Saga handlers are synchronous and do no I/O: they update state and emit messages. The framework saves the state and stages the messages in one transaction.

```csharp
public sealed class CheckoutState : SagaState
{
    public Guid OrderId { get; set; }          // correlation, set by the framework
    public decimal Total { get; set; }
    public string Stage { get; set; } = "Placed";
    public string? CancelReason { get; set; }
}

[Saga(CorrelateBy = "OrderId", Timeout = "00:15:00", StartedBy = typeof(OrderPlaced))]
public sealed class CheckoutSaga : Saga<CheckoutState>
{
    public void Handle(OrderPlaced e) => State.Total = e.Total;

    public void Handle(StockReserved e)
    {
        if (State.CancelReason is not null)      // reserved after we gave up: undo it
        {
            Send(new ReleaseStock(e.OrderId));
            return;
        }
        State.Stage = "StockReserved";
        Send(new AuthorizePayment(e.OrderId, State.Total));
    }

    public void Handle(StockReservationFailed e) =>
        Complete(new OrderCancelled(e.OrderId, State.CancelReason ?? "OutOfStock"));

    public void Handle(PaymentAuthorized e)
    {
        if (State.CancelReason is not null)      // arrived after a timeout or decline
        {
            Send(new VoidPayment(e.OrderId));
            return;
        }
        State.Stage = "Confirmed";
        Publish(new OrderConfirmed(e.OrderId));
    }

    public void Handle(PaymentDeclined e) => Compensate("PaymentDeclined");

    public void OnTimeout()
    {
        if (State.Stage == "Confirmed") return;  // paid and confirmed: wait for shipping
        Compensate("Timeout");
    }

    public void Handle(StockReleased e) => Complete(new OrderCancelled(e.OrderId, State.CancelReason!));
    public void Handle(OrderShipped e)  => Complete();

    private void Compensate(string reason)
    {
        if (State.CancelReason is not null) return;  // already compensating
        State.CancelReason = reason;
        State.Stage = "Compensating";
        Send(new ReleaseStock(State.OrderId));
    }
}
```

Late replies are compensated too. If `PaymentAuthorized` arrives after the timeout fired, the saga voids the authorization instead of confirming the order. After `Complete()`, the framework keeps the saga state as a tombstone for the retention window (`[Saga(Retention = ...)]`, default 7 days), so a late message still reaches the saga instead of being dropped. A message that finds neither an instance nor a tombstone may have overtaken the starting message (they can arrive on different listeners), so it is first retried through the store for `Sagas:NotFoundRetryWindow` (default 2 minutes) without parking its ordering key. After that it is quarantined as `SagaNotFound`, unless the saga declares `static void NotFound(TMessage m, SagaNotFoundContext ctx)`, which may send compensating messages (for example `VoidPayment` for a `PaymentAuthorized` that arrives after retention).

`ReleaseStock` and the original reservation travel on different routes (`ReleaseStock` is a command; the reservation is driven by `OrderPlaced` on Kafka), so a release can overtake the reservation it undoes. Compensating commands must therefore be idempotent and order-tolerant at the receiver: Inventory's `ReleaseStock` handler releases what the order still holds and records the order as released, and a reservation that arrives afterwards is refused. The framework cannot guarantee this across routes, so the saga guide makes it a rule.

For processes that run for days, need human approval or have many branches (returns, fraud review), use the Durable Task, Temporal or Dapr Workflow integration instead.

**Flash-sale admission**

```csharp
[Access(Policy = "Orders.Place")]
[Transactional, Idempotent]
[Admission(Priority.Critical), RateLimit("per-user", PermitsPerSecond = 5)]
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;

[Admission(Priority.BestEffort)]    // shed first under overload
public sealed record GetRecommendations(Guid UserId) : IQuery<IReadOnlyList<ProductDto>>;
```

**Per-SKU ordering, batch indexing and clickstream**

```csharp
[Message("inventory.stock-changed", Version = 1)]
public sealed record StockChanged([property: OrderingKey] string Sku, int Available) : IIntegrationEvent;

[Batch(MaxSize = 1000, MaxWaitMilliseconds = 50)]
[Dedupe(DedupeStrategy.HandlerIsIdempotent)]    // upsert by SKU and version; no inbox needed
public sealed class IndexPriceChanges(ISearchIndex index) : IBatchHandler<PriceChanged>
{
    public ValueTask HandleAsync(ReadOnlyMemory<PriceChanged> batch, CancellationToken ct) =>
        index.UpsertPricesAsync(batch, ct);
}

[Message("storefront.product-viewed", Version = 1), Delivery(DeliveryMode.BestEffort)]
public sealed record ProductViewed(string Sku, Guid? UserId, DateTimeOffset At) : IIntegrationEvent;
```

**Payment gateway error policy**

```csharp
o.Errors.For<AuthorizePayment>()
    .On<HttpRequestException>().RetryInline(2).ThenSchedule(5, Backoff.Exponential(TimeSpan.FromSeconds(1)))
    .On<ContractException>().Quarantine();
```

**AI support assistant**

```csharp
// A governed tool: agents may call it, but only for the signed-in customer's orders
[Access(Policy = "Orders.ReadOwn", Callers = CallerKinds.User | CallerKinds.Agent)]
public sealed record GetOrderStatus(Guid OrderId) : IQuery<OrderStatusDto>;

app.MapMcpTools(tools => tools.Add<GetOrderStatus>(
    "get_order_status", "Look up the status of one of the signed-in customer's orders"));

// Streaming answer for the storefront chat, built on Microsoft.Extensions.AI
public sealed record AskShoppingAssistant(string Question) : IStreamQuery<string>;

public sealed class AskShoppingAssistantHandler(IChatClient chat)
    : IStreamQueryHandler<AskShoppingAssistant, string>
{
    public async IAsyncEnumerable<string> HandleAsync(
        AskShoppingAssistant query, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var update in chat.GetStreamingResponseAsync(query.Question, cancellationToken: ct))
            yield return update.Text;
    }
}
```

### 6.7 Which interface do I use?

| I want to... | Use | E-commerce example | Delivery |
|---|---|---|---|
| Read data | `IQuery<T>` | `GetProduct`, `GetCart` | In-process |
| Change state in this service | `ICommand` / `ICommand<T>` | `AddToCart`, `PlaceOrder` | In-process, transactional if enabled |
| Let other parts of this service react | `IEvent` | `CartAbandoned` → send reminder | In-process, sequential by default |
| Tell other services something happened | `IIntegrationEvent` + `[Message]` | `OrderPlaced` | Outbox, at-least-once, effects deduplicated |
| Ask another service to do one thing | `ICommand` + `[Message]`, routed to a transport | `AuthorizePayment` | Outbox, one consumer |
| Coordinate several services with compensation | `Saga<TState>` | Checkout | Outbox + saga state, one transaction |
| Send high-volume, loss-tolerant signals | `IIntegrationEvent` + `[Delivery(BestEffort)]` | `ProductViewed` | Direct, at-most-once |
| Stream results | `IStreamQuery<T>` | Shopping assistant answer | In-process `IAsyncEnumerable<T>` |
| Expose to HTTP or AI agents | `[Access]` + `MapCommand` / `MapMcpTools` | `PlaceOrder`, `GetOrderStatus` | In-process behind the binding |

**Do not** use integration events for request/reply between services, call another service's database from a handler, do I/O inside a saga handler, or catch and swallow exceptions inside handlers to avoid retries.

### 6.8 Analyzers

| ID | Severity | Rule | Code fix |
|---|---|---|---|
| SNW0001 | Error | Message has no handler | Generate handler stub |
| SNW0003 | Error | Broadcast message type has no handler in a service that receives broadcasts | Add a handler or stop subscribing |
| SNW0002 | Error | Command or query has more than one handler | — |
| SNW0101 | Error | Route is bound to an external entry point (HTTP, gRPC or MCP) but has no `[Access]`. Transport-consumed routes without `[Access]` get implicit `Workload`-only access, governed by the manifest's subscriptions | Insert `[Access(Policy = "")]` |
| SNW0102 | Error | Integration event or remote command has no stable `[Message]` name | Insert name derived from namespace |
| SNW0103 | Warning | Access widened compared with the last manifest | — (CI enforces) |
| SNW0104 | Error | Message schema change breaks compatibility with the last released version | — (CI enforces) |
| SNW0201 | Warning | Blocking on async (`.Result`, `.Wait()`) in a handler | Convert to `await` |
| SNW0202 | Info | Integration event published outside a transactional route (durable but not atomic with your writes) | Add `[Transactional]` |
| SNW0204 | Warning | Handler on a durable route calls an `HttpClient` without passing `IMessageContext.IdempotencyKey` | Pass the key |
| SNW0301 | Error | More than one `[OrderingKey]` on a message | — |
| SNW0302 | Error | Ordered route uses an error action that breaks per-key order (`Requeue`) | Replace with `ThenSchedule` |
| SNW0303 | Warning | Literal runtime topic matches no declared topic pattern | Add the pattern to `o.Topics.Allow` |
| SNW0403 | Error | After-commit hook writes through the unit of work (the transaction has already committed) | Move the write to an after hook |
| SNW0501 | Error | A module calls another module's internal route | Expose the route or publish an event |
| SNW0601 | Warning | Message on a transport route carries personal-data properties but is not `[Encrypted]` | Add `[Encrypted]` |
| SNW0401 | Error | Saga handler is `async` or performs I/O | Move the work to a command handler |
| SNW0402 | Error | Message handled by a saga has no correlation property | — |

Startup errors follow the same style: what is wrong, which route, and how to fix it.

## 7. Runtime design

### 7.1 Pipeline

Every dispatch runs the same fixed stages. Developers add behaviors only in the marked slot.

| # | Stage | Notes |
|---|---|---|
| 1 | Telemetry | Skipped entirely when no listener is attached; sampled per route |
| 2 | Admission | Rejects expired deadlines; adaptive concurrency limit; sheds by priority under overload |
| 3 | Access guard | Internal routes: in-process caller check only. Protected routes: authentication and policy via ASP.NET Core authorization; decisions cached per caller and route |
| 4 | Rate limit | Per user, tenant or route (`System.Threading.RateLimiting`) |
| 5 | Validation | Sinew's own validator interface, backed by `Microsoft.Extensions.Validation` (source-generated) or a registered validator. The adapter uses the experimental API (ASP0029) on .NET 10 and the stable, reshaped API on .NET 11, so validators look the same on both |
| 6 | Resource authorization | Optional `IResourceAuthorizer<TMessage>` for ownership checks that need data |
| 7 | **Behaviors** | Ordered by `Order`; woven only into routes whose message satisfies the behavior's generic constraints |
| 8 | Unit of work | Idempotency reservation, then handler, then save and commit (business + receipt + outbox + dedupe record) |
| 9 | Handler | Runs in the caller's DI scope |

`SendAsync` returns the result and throws on failure, which is what most code wants. `TrySendAsync` returns `DispatchResult<T>` without throwing for expected failures (shed, denied, invalid, conflict); endpoint bindings use it so the overload, deny and validation paths do not pay for exceptions.

### 7.2 Fast path

- The generator emits a closed invoker per route. `SendAsync<TMessage, TResult>` finds it through a generic static slot (no dictionary lookup). `Send(object)` uses a generated `FrozenDictionary<Type, Invoker>`.
- Each route's pipeline is emitted as straight-line code. `Next<,>` is a struct continuation, so a call that completes synchronously allocates nothing (benchmark gate in section 8.8).
- Polymorphic and open-generic handlers are expanded at compile time over the message types the compilation knows about.
- Optional: interceptors, stable since the .NET 9.0.2xx SDK, can rewrite direct `SendAsync` call sites in the consuming project into invoker calls, as ASP.NET Core's Request Delegate Generator does.
  - The generator emits `[InterceptsLocation(version, data)]` from `GetInterceptableLocation`.
  - The consuming project opts in through `InterceptorsNamespaces`, which the package's build props can set.
  - Calls through interfaces, delegates or precompiled assemblies are not intercepted, so the generic static slot stays the baseline.

### 7.3 Caller identity

Each entry adapter sets a `CallerContext` (identity, tenant, deadline) on a scoped accessor before dispatching:

| Entry | Caller kind | Identity |
|---|---|---|
| ASP.NET Core | `User` or `Service` | Verified claims from host authentication |
| Consumer host | `Workload` | The consuming service's identity; original user kept for audit only. Routes consumed from a transport must allow `Workload` in `[Access(Callers = ...)]`; the default (`User`, `Service`, `Workload`) does |
| Background job | `System` | `CreateSystemScope("job-name")` |
| MCP tool | `Agent` | The agent's identity plus the user it acts for; never the user's full privileges |
| IoT ingress | `Device` | Device identity verified by the IoT broker |

Nested dispatch inherits the caller and the remaining deadline.

**Deadlines stop at the outbox.** A durable message never inherits a request's deadline: dropping `OrderPlaced` because an HTTP timeout passed would lose an order. Message types that really expire (for example a flash-sale price hold) declare it with `[Expires(Seconds = 300)]`, and expired messages go to quarantine rather than disappearing.

A handler that needs to act as the system calls `dispatcher.AsSystem("reason").SendAsync(...)`; this is allowed only on routes that accept `System` callers and is always audited. Nothing uses `AsyncLocal`.

### 7.4 Durable messaging

1. The unit of work commits business rows, the idempotency receipt, saga state and outbox rows in one database transaction.
2. The relay moves committed rows to the transport (relay modes below).
3. The consumer host checks the envelope, then runs the handler's writes and the duplicate-detection record in one transaction, then settles the message with the broker.

**Delivery modes**

| Mode | Guarantee | Typical latency | E-commerce use |
|---|---|---|---|
| Local | In-process call | Nanoseconds | `GetProduct`, `PlaceOrder` |
| Durable (default for integration events and remote commands) | At-least-once delivery; effects deduplicated | Milliseconds | `OrderPlaced`, `AuthorizePayment` |
| BestEffort | At-most-once, no outbox | Sub-millisecond | `ProductViewed` |

**Relay modes**

| Mode | How it works | Writes per message on the source DB | Use at |
|---|---|---|---|
| Signal + sweeper | Signalled after commit; claims rows with lease and fence; marks sent; sweeper recovers crashes | Insert + claim + mark + cleanup | T1–T2 |
| CDC | Tails the database change log (PostgreSQL logical decoding, SQL Server CDC, Cosmos DB change feed, DynamoDB Streams); checkpoints its log position | Insert only; cleanup by partition drop | T3–T4. Latency differs by store. PostgreSQL logical decoding is typically sub-second. The Cosmos DB change feed is near real-time, but its processor waits 5 s by default when idle, so tune the poll delay. SQL Server CDC polls every 5 s, and Azure SQL Database runs capture on a fixed 20 s schedule with no SLA |

**Duplicate-handling strategies** (per consumer; the default is chosen by the scale tier)

| Strategy | How it works | Cost | Use for |
|---|---|---|---|
| Inbox table | Insert (tenant, consumer, message ID) in the handler's transaction | One row per message | Default; any transport |
| Offset checkpoint | Store, per partition, the contiguous watermark plus a compact set of completed offsets above it, in the handler's transaction. The set is needed because key-parallel processing finishes messages out of order. On restart, seek to the watermark and skip completed offsets | One row per partition per transaction | Kafka consumer groups (not share groups), Event Hubs and other ordered logs at T3–T4 |
| Handler is idempotent | No record; the handler's write is naturally idempotent (upsert with version, conditional update) | None | Projections, search indexing |

**Envelope.** Fields follow CloudEvents 1.0: the required `id`, `source`, `specversion` and `type`, plus the optional `time`, `dataschema` and `datacontenttype`. Extensions carry tenant, causation ID, ordering key, optional expiry, origin region and cell. Each adapter maps them to broker headers using the CloudEvents protocol bindings (Kafka, AMQP, MQTT, HTTP), so non-.NET services can read them. Trace context travels in each transport's native W3C `traceparent` header. Telemetry routes can use a compact binary envelope to save bytes. The payload is stored as bytes and sent unchanged; the duplicate-conflict check hashes those bytes. Payloads above the transport's limit (per-transport limits in section 7.15) go through **claim check**: the body goes to blob storage and the envelope carries a reference.

**Codecs.** System.Text.Json with source-generated contexts by default; Protobuf, MessagePack and Avro (with schema registry) as optional packages.

### 7.5 Transport SPI and capabilities

The framework owns delivery guarantees. A transport only says what its broker can do natively, and the framework fills each gap from the database.

| Concern | Azure Service Bus | RabbitMQ | Kafka | Framework rule |
|---|---|---|---|---|
| Settlement | Peek-lock complete / abandon | ack / nack | Consumer groups: offset commit. Share groups (4.2+): per-record accept / release / reject / renew | `Complete`, `RetryLater`, `Reject` on the received message; in consumer-group mode the Kafka adapter commits a contiguous per-partition watermark |
| Deduplication | Native window, optional (Standard and Premium tiers) | None on classic and quorum queues; Streams have publisher dedupe | Idempotent producer and transactions (Kafka to Kafka only); no business-key dedupe | Inbox, offset checkpoint or idempotent handler is always the authority |
| Delayed delivery | Scheduled messages | Quorum queues: native delayed messages (4.4) and delayed retry (4.3); otherwise TTL + dead-letter exchange. The delayed-message plugin is archived | None | Retries scheduled in the database via outbox `due_at` in time buckets; native scheduling used when available |
| Ordering | Sessions | Single active consumer or consistent-hash exchange | Partition key (consumer groups only; share groups do not order) | `OrderingKey` in the envelope; one in-flight message per key; startup rejects ordered routes on a transport or mode that cannot order |
| Parallelism | Sessions or competing consumers | Competing consumers | Consumer groups: partitions, plus key-parallel processing inside a partition. Share groups: more consumers than partitions | Consumers process different keys concurrently and commit offsets only up to the lowest unfinished one |
| Dead-letter | Native DLQ | Dead-letter exchange | Consumer groups: none. Share groups: DLQ topic (4.4+) | Database quarantine is the record; native DLQ is mirrored |
| Long handlers | Lock renewal (lock max 5 min) | `consumer_timeout` (30 min default; enforced only on quorum queues from 4.3) | `max.poll.interval.ms` (5 min default); share groups: record lock (30 s default, renewable) | Adapter keeps the lease alive or pauses the partition |
| Replay | Redrive from DLQ | Re-publish | Offset reset | Operator API; replay mode for projections bypasses dedupe and is rate-limited |

```csharp
public sealed record TransportCapabilities(
    SettlementModel Settlement, OrderingModel Ordering,
    bool NativeDeduplication, TimeSpan? DeduplicationWindow,
    bool NativeDelayedDelivery, TimeSpan? MaxDelay,
    bool NativeDeadLetter, bool LeaseRenewal, int MaxMessageBytes,
    bool BrokerSideFiltering, bool PerKeyOrderingAcrossConsumers);

public interface ITransport : IAsyncDisposable
{
    string Name { get; }
    TransportCapabilities Capabilities { get; }
    ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct);
    ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct);
    ValueTask ProvisionAsync(TopologyPlan plan, CancellationToken ct);   // development only
}
```

**Kafka has two consumer modes.** Consumer groups give per-key order and suit integration events such as `OrderPlaced`. Share groups (KIP-932, production-ready since Kafka 4.2) turn a topic into a work queue: per-record settlement, a delivery count, a native dead-letter topic from 4.4, and more consumers than partitions, but no ordering. The Kafka adapter supports both modes per route and reports different capabilities for each. Share-group routes use the inbox strategy, because offset checkpoints need one consumer per partition to own a contiguous range of offsets.

Adapters: Azure Service Bus, Azure Event Hubs, RabbitMQ, Kafka, Amazon SQS/SNS, Google Pub/Sub, PostgreSQL and SQL Server database queues, in-memory and durable-local; MQTT is designed but deferred (section 18.1). A **Dapr pub/sub adapter** gives access to every broker Dapr supports and lets non-.NET services join through their own Dapr sidecars. Each adapter maps logical routes to physical topology (Service Bus topic and subscription, RabbitMQ exchange, queue and binding, Kafka topic and consumer group). Auto-provisioning is for development; production topology is exported from the manifest (`dotnet sinew topology`) into Bicep or Terraform.

Every adapter must pass the same **conformance kit** (section 13). Passing it is what "pluggable" means.

### 7.6 Message store and unit of work

| Interface | Responsibility |
|---|---|
| `IMessageStore` | Append outbox rows; claim with lease and fence (signal mode) or expose a change feed (CDC mode); schedule retries |
| `IDedupeStore` | Inbox insert-if-absent, or offset checkpoint per partition; bulk variants for batches |
| `IIdempotencyStore` | Receipt per (tenant, caller, route, client key) with request hash; time-partitioned with TTL |
| `ISagaStore` | Saga state with optimistic concurrency, saved in the same transaction as outgoing messages |
| `IQuarantineStore` | Poison messages with reason code; operator redrive |
| `IUnitOfWork` | Join the business transaction: EF Core, ADO.NET / Dapper, or a partition-scoped NoSQL transaction; savepoints where the store supports them |

| Store | Transaction scope for outbox + business data |
|---|---|
| SQL Server, PostgreSQL | Database transaction |
| Cosmos DB | Transactional batch within one logical partition. The partition key (for example customer ID) must co-locate the order, its idempotency receipt and its outbox document. Limits: 100 operations and 2 MB per batch. Cross-partition transactions are in preview and not relied on |
| DynamoDB | `TransactWriteItems` (outbox item written with the business items); up to 100 items and 4 MB per transaction, so the outbox rows of one transaction share that budget |
| MongoDB (deferred) | Multi-document transaction |
| SQLite (deferred) | Database transaction (edge gateways, store-and-forward) |

### 7.7 Message lifecycle

See the [message lifecycle diagram](diagrams/04-message-lifecycle.html).

| State | Meaning | Leaves by |
|---|---|---|
| Staged | Outbox row written inside the business transaction | Commit (or disappears on rollback) |
| Ready | Committed and due | Relay claims it, or CDC reads it |
| Claimed | Leased by one relay worker | Broker ack → Delivered; lease lost → Lease expired |
| Lease expired | Relay crashed or timed out | Reclaimed → Ready (same message ID) |
| Delivered | Broker accepted it; consumer is processing | Handler commit or duplicate → Processed; transient failure → Retry scheduled; invalid → Quarantined |
| Retry scheduled | Waiting for `due_at` with backoff and jitter | Due → Ready; budget exhausted → Quarantined |
| Processed | Dedupe record written and broker settled | Terminal |
| Quarantined | Needs an operator | Terminal unless redriven |

### 7.8 Checkout saga

See the [checkout saga diagram](diagrams/06-checkout-saga-lifecycle.html).

| State | Meaning | Leaves by |
|---|---|---|
| Placed | Order and `OrderPlaced` committed; 15-minute timeout started | `StockReserved` → Stock reserved; `StockReservationFailed` → Cancelled |
| Stock reserved | Inventory decremented per SKU | `PaymentAuthorized` → Payment authorized; gateway error → Payment retry; declined or timeout → Compensating |
| Payment retry | Payments is retrying the gateway with backoff | Retry → Stock reserved |
| Payment authorized | Payment held with idempotency key = order ID | Confirm → Confirmed |
| Confirmed | `OrderConfirmed` published to Shipping | `OrderShipped` → Shipped |
| Compensating | `ReleaseStock` sent | `StockReleased` → Cancelled |
| Shipped | Saga complete | Terminal |
| Cancelled | `OrderCancelled` published with the reason | Terminal |

A `PaymentAuthorized` that arrives in Compensating or Cancelled triggers `VoidPayment`. Completed sagas stay as tombstones for the retention window so late messages are handled, not lost. Saga state uses optimistic concurrency, so a timeout and a reply arriving together cannot both win.

### 7.9 Routing, topics and broadcast

A message reaches its destination in one of four ways:

| Routing | Declared by | E-commerce example | Use for |
|---|---|---|---|
| Static route | `[Message]` name matched by a `Routes` pattern in configuration | `orders.*` → `events` transport | Most integration events and remote commands |
| Topic template | `[Topic("pricing.{Region}.{Category}")]` on the message; values come from its properties | `PriceChanged` → `pricing.au.electronics` | Subscribers that care about a subset (one region's storefront, one category's indexer) |
| Runtime topic | `dispatcher.PublishToTopicAsync("pricing.au.flash-sale", msg, ct)` | A flash sale announced to one region | Destinations known only at runtime |
| All instances | `dispatcher.BroadcastToInstancesAsync(new InvalidatePriceCache(sku), ct)` | Price cache invalidation on every running Catalog instance | Control messages to every instance of this service |

```csharp
[Message("pricing.price-changed", Version = 1)]
[Topic("pricing.{Region}.{Category}")]
public sealed record PriceChanged(string Sku, string Region, string Category, decimal Price) : IIntegrationEvent;

// Only Australian prices, from any category
[Subscribe("pricing.au.*")]
public sealed class AuStorefrontPriceCache(IPriceCache cache) : IEventHandler<PriceChanged> { /* ... */ }
```

**Topics are governed.** Topic templates and the patterns that runtime topics may match are declared (`o.Topics.Allow("pricing.{region}.*")`) and appear in the manifest. A runtime topic outside every declared pattern is rejected at dispatch, and analyzer SNW0303 flags literal topics that cannot match. Wolverine passes topic strings straight to the broker, so new destinations never show up in review.

**Topics are durable.** A topic publish goes through the outbox like any integration event; the resolved topic is stored on the outbox row.

| Transport | Topic maps to | Subscriber filter |
|---|---|---|
| RabbitMQ | Topic-exchange routing key | Binding pattern (`pricing.au.*`, `pricing.#`) |
| Azure Service Bus | One Service Bus topic per message family; the resolved topic in the `Subject` property | Subscription correlation filter on `Subject`; SQL filter for wildcards |
| Kafka, Event Hubs | One Kafka topic per message family, resolved topic in a header; or one Kafka topic per value when the set of values is small and declared | Consumer-side filter (Kafka cannot filter on the broker), so every subscriber still reads the whole family |
| Amazon SNS + SQS | One SNS topic per family; the resolved topic in the `topic` message attribute and each placeholder value in `topic_<placeholder>` | Subscription filter policy: `prefix` on `topic` for trailing wildcards; equality on placeholder attributes for inner wildcards |
| Google Pub/Sub | One Pub/Sub topic per family; the same `topic` and `topic_<placeholder>` attributes | Subscription filter (`hasPrefix(attributes.topic, "pricing.au.")` or attribute equality); filters cannot change after creation, so a pattern change replaces the subscription |
| MQTT (deferred) | Topic path `pricing/au/electronics` | `+` and `#` wildcards |
| Dapr | Topic name, with the resolved topic in the CloudEvents `subject` | Dapr routing rules |

**Broadcast to all instances** uses a non-durable per-instance subscription (an auto-delete Service Bus subscription, an exclusive RabbitMQ queue, or a unique Kafka consumer group reading from the latest offset). Delivery is at most once, so caches it invalidates must also have a TTL as a backstop. Analyzer SNW0003 requires a handler for every broadcast message type; Wolverine drops such messages silently on nodes that have no handler.

### 7.10 Partitioned sequential processing

Messages about the same order, SKU or customer must run one at a time and in order. Messages about different keys should run in parallel. This must work on every transport, including those with no per-key ordering (RabbitMQ classic queues, SQS standard queues, Kafka share groups). See [diagram 7](diagrams/07-partitioned-sequential-processing.html).

**The ordering key** is resolved in this order. The first match wins:

1. Set explicitly on the send (`o => o.OrderingKey = ...`).
2. The `[OrderingKey]` property on the message.
3. A global rule: `o.Ordering.ByMessage<IOrderEvent>(e => e.OrderId)`, `ByTenant()`, or `ByProperty("OrderId", "Id")`. The generator emits the accessors, so no reflection is used.
4. The saga correlation ID, for messages a saga handles. Within one listener, one saga instance therefore never processes two messages at once. A saga fed by several listeners (checkout reads `OrderPlaced` from Kafka and payment replies from Service Bus) can still see two messages for the same instance at the same time; the optimistic-concurrency check on `Version` makes one of them retry, so conflicts are rare rather than impossible.

A message with no key is unordered and runs in parallel.

| Scope | How it works | Use |
|---|---|---|
| In-process | Keyed lanes in a local queue: `[LocalQueue("loyalty", Ordered = true, MaxParallelism = 16)]` | Background work inside one service |
| Consumer, any transport | The consumer host's keyed scheduler: one in-flight message per key, many keys in parallel | Every ordered route; inside each Kafka partition (key-parallel) |
| Native broker ordering | Service Bus session ID, Kafka partition key, SQS FIFO message group, RabbitMQ single active consumer per shard | Preferred whenever the broker supports it |
| Sharded publishing | The relay hashes the key to one of N shard destinations, and each shard has one active consumer: `o.Route("orders.*").To("events").Sharded(16)` | Brokers with no per-key ordering across competing consumers |
| Cluster-wide shard ownership | Shards are leased to instances by the same lease and fencing service the relay uses; scale-out rebalances with a drain handoff | Sharded publishing with automatic failover |

**One lane per key, not per slot.** Wolverine hashes keys into a fixed number of slots, so unrelated orders that share a slot wait for each other. Sinew keeps a lane per active key, so a slow order delays only its own messages.
- `MaxActiveKeys` bounds memory, and idle lanes are evicted.
- Ready lanes are served round-robin, with the per-tenant fairness from section 8.5 on top.

**Retries keep the order.** When a message for key K fails and is scheduled for retry, key K is parked. Later messages for K wait behind it, and other keys carry on.
- Waiting messages stay in memory up to a limit.
- Past that limit, the consumer either pauses the shard or partition, or moves them to the store's parked table and settles them with the broker.
- When retries run out, the route's poison policy decides:
  - `OnPoison.ParkKey` (default for ordered routes): the key stays blocked and an alert fires.
  - `OnPoison.SkipAndContinue`: the message is quarantined and the key is released.

Wolverine's native-ack mode accepts that redelivery can reorder messages; Sinew makes that choice explicit per route. Analyzer SNW0302 rejects a `Requeue` error action on an ordered route, because requeueing to the back of the queue breaks the order.

**Rebalancing hands off cleanly.**
1. The old owner of a shard or partition stops taking new messages.
2. It finishes in-flight work within a drain timeout and commits.
3. It releases the lease.
4. The new owner starts.

A slow former owner that commits late fails the fencing check, so its work is discarded instead of applied twice.

```csharp
// Every lifecycle event for one order runs in sequence, in every consumer
o.Ordering.ByMessage<IOrderEvent>(e => e.OrderId);

// RabbitMQ classic queues have no per-key order across competing consumers: shard by key
o.Route("orders.*").To("events").Sharded(shards: 16);

[LocalQueue("loyalty", Ordered = true, MaxParallelism = 16)]
public sealed class AwardLoyaltyPoints(LoyaltyDb db) : IEventHandler<OrderConfirmed> { /* ... */ }
```

At startup the host picks native ordering when the transport has it, otherwise sharded publishing, and otherwise refuses to start. Ordering caps a single key's throughput at one message per handler duration, so hot keys still need the bucketing in section 8.5.

### 7.11 Middleware: behaviors, hooks and exception handling

| Kind | When it runs | Interface | E-commerce use | MediatR / Wolverine equivalent |
|---|---|---|---|---|
| Behavior | Around everything after it; can short-circuit | `IBehavior<TMessage, TResult>` | Response caching for `GetProduct`, timing, feature flags | `IPipelineBehavior` / middleware |
| Before hook | Before the handler, inside the transaction; returns `Continue`, or stops with a result, `NotFound` or a validation problem | `IBeforeHandler<TMessage>` | Reject `CancelOrder` once the order has shipped | `IRequestPreProcessor` / `Before`, `Load`, `Validate` |
| After hook | After the handler, before commit | `IAfterHandler<TMessage, TResult>` | Write an audit record in the same transaction | `IRequestPostProcessor` / `After` |
| After-commit hook | After commit and outbox hand-off. Failures are logged and never roll back | `IAfterCommit<TMessage, TResult>` | Push order status to the shopper over SignalR; evict caches | — / `AfterCommit` |
| Finally hook | Always | `IFinallyHandler<TMessage>` | Release a distributed lock | — / `Finally` |
| Exception handler | On a matching exception; may return a fallback result | `IExceptionHandler<TMessage, TResult, TException>` | Gateway timeout → "payment pending" receipt | `IRequestExceptionHandler` / HTTP `OnException` |
| Exception action | On a matching exception; side effect only, then rethrows | `IExceptionAction<TMessage, TException>` | Page the payments on-call | `IRequestExceptionAction` / — |
| Stream behavior | Around a streamed query | `IStreamBehavior<TQuery, TItem>` | Token budget on the shopping assistant | `IStreamPipelineBehavior` / — |
| Event publish strategy | How local event handlers run | `[PublishStrategy(Sequential)]`, `Parallel`, or a custom `IEventPublisher` | Send the confirmation email and award points in parallel | `INotificationPublisher` / — |

**Where middleware applies** is decided at build time:
- By generic constraint: `AuditBehavior<TMessage, TResult> where TMessage : IAuditable` is woven only into matching routes. Wolverine's `Before` methods are not filtered by message type.
- By attribute on the message or handler: `[Use(typeof(FraudCheck<,>))]`.
- By namespace or assembly: `[assembly: ApplyBehavior(typeof(TenantAudit<,>), Namespace = "Shop.Orders.*")]`.
- Globally: `o.Behaviors.Add(typeof(Timing<,>), order: 100)`.

Each route's pipeline is emitted as straight-line code, like Wolverine's generated handlers but at compile time, and is listed in the manifest. A reviewer therefore sees when a route loses auditing. `dotnet sinew explain PlaceOrder` prints the stages in order. Behaviors may check feature flags at runtime, but which behaviors a route has is fixed at build time.

```csharp
public sealed class OnlyCancelUnshippedOrders(OrdersDb db) : IBeforeHandler<CancelOrder>
{
    public async ValueTask<HookResult> BeforeAsync(CancelOrder cmd, CancellationToken ct)
    {
        var status = await db.Orders.Where(o => o.Id == cmd.OrderId).Select(o => o.Status).SingleOrDefaultAsync(ct);
        return status switch
        {
            null                 => HookResult.NotFound($"Order {cmd.OrderId}"),
            OrderStatus.Shipped  => HookResult.Invalid("Shipped orders are returned, not cancelled"),
            _                    => HookResult.Continue,
        };
    }
}
```

`NotFound` and `Invalid` become 404 and 400 ProblemDetails on HTTP bindings, and quarantine with a reason on message routes.

### 7.12 Scheduling, local queues, tenancy and other runtime features

**Scheduling and cancellation**

```csharp
// Remind the shopper in one hour unless they check out
ScheduledMessageId reminder = await dispatcher.ScheduleAsync(new SendCartReminder(cartId), TimeSpan.FromHours(1), ct);

// Cancelled in the same transaction only when the schedule and the cancel share a message store
// (a modular monolith). Across services, Cart cancels when it consumes OrderPlaced, and the
// SendCartReminder handler checks the cart's state before sending anything.
await dispatcher.CancelScheduledAsync(cart.ReminderId, ct);

// Recurring, once per due time across the cluster
o.Recurring<RebuildBestSellers>("0 */15 * * * *", overlap: Overlap.Skip, missed: Missed.RunOnce);
```

- **Scheduled messages** are outbox rows with a due time, so scheduling and cancelling commit atomically with business data. Native broker scheduling is used for the final hop when the transport has it.
- **Recurring messages** run once per due time cluster-wide, through a lease. Operators can pause, resume or trigger them through an audited, access-controlled API.

**Local queues**

| Mode | Guarantee | E-commerce use |
|---|---|---|
| Buffered | In memory, bounded with back pressure; lost on a crash | Enriching clickstream before export |
| Durable | Through the outbox to the durable-local transport; survives restarts | Order emails, loyalty points |

Each local queue sets `MaxParallelism`, `Ordered`, `[Timeout]` and an error policy.

When an event has several handlers, each handler is an independent consumer, with its own dedupe record, retries and quarantine. A failing email handler never re-runs the loyalty handler. MediatR runs all handlers in one call. Wolverine makes the same choice with its `Separated` mode, which becomes its only mode in 7.0.

**Error actions** (per message type, per exception, or by attribute such as `[Retry(3)]`):

| Action | Effect |
|---|---|
| `RetryInline(n)`, `RetryWithCooldown(...)` | Retry immediately, or after short delays, while holding the message |
| `ThenSchedule(n, backoff)` | Release the message and retry later through the store, with jitter |
| `PauseListener(duration)` | Stop the route's listener, for example when the payment gateway throttles |
| `Requeue()` | Put the message back at the end of the queue. Not allowed on ordered routes (SNW0302) |
| `CircuitBreaker(...)` | Set on a listener (`o.Errors.Listener("payments")`), not per message: pauses the listener when its failure ratio crosses a threshold |
| `Quarantine()`, `Discard()` | Park for an operator, or drop knowingly (`Discard` is audited) |
| `PublishFault()` | Publish `Fault<TMessage>` so a saga or monitor can react |
| `Custom<TAction>()` | Run your own continuation |

```csharp
o.Errors.For<AuthorizePayment>()
    .On<HttpRequestException>().RetryInline(2).ThenSchedule(5, Backoff.Exponential(TimeSpan.FromSeconds(1)).WithJitter())
    .On<GatewayThrottledException>().PauseListener(TimeSpan.FromSeconds(30))
    .On<ContractException>().Quarantine()
    .OnExhausted().PublishFault();
```

**Other features**

| Feature | Design |
|---|---|
| Handler timeouts | `[Timeout(Seconds = 30)]` cancels the token; a timeout on a message counts as a transient failure |
| Pure handlers (optional) | A handler implements `IPureCommandHandler<TCommand, TResult>` and returns `Handled.With(receipt).Publish(new OrderPlaced(...))` instead of injecting `IDispatcher`. The messages are staged exactly as `PublishAsync` stages them, and tests need no mocks |
| Request/reply between services | `dispatcher.RequestAsync<TReply>(cmd, timeout)` over a reply-to queue. It is not durable and not recommended (prefer HTTP, gRPC or a saga); it exists for migration from Wolverine's remote `InvokeAsync` and MassTransit's request client. Sagas reply with `Reply(...)` |
| Multi-tenancy | Isolation models, tenant catalog, relay per tenant database and lifecycle: section 7.13 |
| Header propagation | Allowlisted headers (`o.Propagate.Headers("x-channel", "x-experiment")`) and W3C baggage flow from incoming to outgoing messages; credentials never do |
| Business-key dedupe | `[Dedupe(Key = nameof(PaymentWebhook.EventId))]` keys the inbox on a business identifier, for producers that do not reuse message IDs (payment provider webhooks) |
| Payload encryption | `[Encrypted]` envelope-encrypts the payload (AES-256-GCM, data key wrapped by Key Vault or KMS, optional per-tenant keys). Headers stay readable for routing. Analyzer SNW0601 requires it on transport routes whose messages carry properties classified as personal data |
| Unknown messages | Quarantined with a reason, never discarded silently (Wolverine's default is to log and discard) |
| Quarantine operations | Query by route, reason or tenant. Group by failure fingerprint (exception type plus top frame). Replay or discard in bulk with a rate limit, and audit every action. The admin endpoints sit behind an access policy |
| Interop | Envelope mappers for MassTransit and NServiceBus, so services exchange messages with existing ones during migration; raw JSON for non-.NET producers; CloudEvents |
| Database-queue transport | PostgreSQL or SQL Server tables as the queue for T1 services without a broker (`FOR UPDATE SKIP LOCKED`, with `LISTEN/NOTIFY` wake-up on PostgreSQL). Same conformance kit |
| Serverless hosting | Azure Functions and AWS Lambda hosts run no background agents. The outbox is flushed after commit within the invocation, with CDC or a timer-triggered sweeper as the backstop |
| Modular monolith | Modules in one process keep separate stores and talk through durable local queues. Analyzer SNW0501 fails the build when one module calls another module's internal route |
| Message IDs | UUIDv7 (`Guid.CreateVersion7()`) for index locality in outbox and inbox tables |

### 7.13 Multi-tenancy

The marketplace treats each seller as a tenant: thousands of small sellers, plus a few large brands that need their own database and data residency. One codebase serves all of them, and a **tenant catalog** decides each tenant's isolation.

| Model | Isolation | How the store works | E-commerce use |
|---|---|---|---|
| Shared | Logical, enforced by the database | One database. `tenant_id` leads every framework table key. PostgreSQL and SQL Server use row-level security on business tables. Cosmos DB uses the tenant as the first level of a hierarchical partition key. DynamoDB prefixes partition keys with the tenant | Long tail of small sellers |
| Schema per tenant | Per-schema permissions | One schema per tenant on PostgreSQL or SQL Server | Hundreds of mid-size sellers |
| Database per tenant | Separate data, backups, keys and region | The catalog gives each tenant's connection and region | Large brands, regulated tenants |
| Cell per tenant group | Separate compute, brokers and databases | Tenant → cell mapping (section 8.6) | The largest tenants; data residency |

Models can be mixed. A seller can move from shared to dedicated without code changes:
1. Pause the tenant's relay.
2. Copy its data.
3. Switch its catalog entry.
4. Resume the relay.

```csharp
o.Tenancy(t =>
{
    t.ResolveFrom(TenantSource.Claim("tid"), TenantSource.Subdomain());   // first match wins
    t.Catalog<SqlTenantCatalog>();     // per tenant: model, connection, region, key, limits, status
    t.Default(TenancyModel.Shared, Isolation.RowLevelSecurity);
});
```

| Concern | Design |
|---|---|
| Resolution | `ITenantResolver` per entry adapter: claim, header, subdomain, route or API key. An unknown or suspended tenant gets 404 on HTTP and quarantine on messages |
| Propagation | The tenant travels as an envelope extension. Consumers check it against the tenants their workload identity may serve (section 10) |
| Store resolution | `IUnitOfWork`, `IMessageStore` and EF Core `DbContext` instances are resolved per tenant through factories. Connection pools are budgeted per database |
| Relay | One relay worker per tenant database, spread across instances by leases. Idle tenants are polled less often. A failing tenant database is backed off without stopping others. CDC needs one change stream per database (for example one PostgreSQL replication slot each), so database-per-tenant at large tenant counts uses signal mode |
| Brokers | Default: a shared broker with the tenant in the envelope. Optional: a broker namespace, vhost or cluster per tenant. A topic per tenant is avoided except on MQTT, because topic counts explode |
| Keys | Idempotency receipts, dedupe records, ordering keys and saga correlation all include the tenant |
| Noisy neighbours | Per-tenant quotas and rate limits at admission, weighted fair queueing and per-tenant concurrency caps in consumers (section 8.5) |
| Encryption and residency | Optional per-tenant data keys in Key Vault, AWS KMS or Cloud KMS. The tenant's region in the catalog keeps its data and messages in that region |
| Onboarding and offboarding | Operator workflows (sagas). Onboarding provisions the database or schema, runs framework migrations and registers the tenant. Offboarding drains the tenant's outbox, exports its data, deletes it on schedule and destroys its key (crypto-shredding) |
| Observability | Tenant tag on metrics with a cardinality guard: the top N tenants plus "other" |
| Testing | The test host runs several tenants. The conformance kit includes cross-tenant leakage tests for every store |

### 7.14 Idempotent delivery, end to end

No network system delivers exactly once. Sinew promises **effectively-once processing**: delivery is at least once, and every effect is applied once. Broker features called "exactly once" are used where they exist, but only to save work. They cover only the broker's own boundary, so the framework's dedupe records stay the authority:
- Kafka transactions;
- Pub/Sub exactly-once subscriptions;
- SQS FIFO and Service Bus duplicate detection.

| Layer | Where duplicates come from | Mechanism | Window |
|---|---|---|---|
| 1. API entry | Shopper retries, double clicks, gateway retries | `Idempotency-Key` receipt with a request hash. The same key with a different payload returns 409. A concurrent duplicate waits for the first result | 24 hours by default, per route |
| 2. Producer | Relay crash after send; retried business transaction | The message ID (UUIDv7) is assigned when the message is staged and never regenerated, so the relay resends the same ID | Until delivered |
| 3. Broker | Producer retries | Native dedupe where available: Service Bus duplicate detection, SQS FIFO deduplication ID, Kafka idempotent producer, Pub/Sub exactly-once subscriptions | The broker's window; an optimisation only |
| 4. Consumer | Redelivery after a crash, lock loss, rebalance or replay | A dedupe record committed with the handler's effects, per handler: inbox row, offset checkpoint, business key, or an idempotent handler | At least the longest redelivery or replay horizon (7 days by default) |
| 5. Downstream calls | A handler retried after it already called the payment gateway or sent an email | `IMessageContext.IdempotencyKey` is derived from the message ID and handler, and is the same on every attempt. Pass it to providers that accept idempotency keys. For providers that do not, record the intent before the call and confirm after it | The provider's window |
| 6. Sagas | Duplicate or late replies | Saga state version, a processed-message set per saga instance, and tombstones (section 7.8) | Saga retention |
| 7. Replay | Operator redrive | Replays keep the original IDs, so dedupe still applies. Projection rebuilds bypass dedupe explicitly and are rate-limited | — |

```csharp
public sealed class AuthorizePaymentHandler(IPaymentGateway gateway, IMessageContext message, IDispatcher dispatcher)
    : ICommandHandler<AuthorizePayment>
{
    public async ValueTask HandleAsync(AuthorizePayment cmd, CancellationToken ct)
    {
        // Same key on every retry: the gateway returns the first authorization instead of charging twice
        var auth = await gateway.AuthorizeAsync(cmd.OrderId, cmd.Amount, message.IdempotencyKey, ct);
        await dispatcher.PublishAsync(new PaymentAuthorized(cmd.OrderId, auth.Id), ct);
    }
}
```

**Rules the framework enforces**
- **IDs are not reused.** A message ID never carries different content. The consumer compares payload hashes, and a mismatch is quarantined as `IdConflict`.
- **Dedupe commits with effects.** The dedupe record and the effects commit in one transaction. When that is impossible, the handler must be idempotent and declare it, and startup reports the route. Two examples:
  - a Cosmos DB write outside the record's partition;
  - a DynamoDB transaction over its 100-item limit.
- **Retention covers redelivery.** At startup the host compares dedupe retention with the broker's redelivery and replay horizon (for example Kafka retention or Pub/Sub seek). It warns when duplicates could outlive their dedupe records.
- **Outbound calls carry a key.** Analyzer SNW0204 warns when a handler on a durable route calls an `HttpClient` without passing `IMessageContext.IdempotencyKey`.
- **Duplicates are visible.** A duplicates-detected metric is reported per layer.

### 7.15 Cloud platforms and databases

Sinew runs on Azure, AWS and Google Cloud with the same feature code. Only configuration changes. Facts below were checked against each provider's documentation on 5 December 2026.

**Building blocks by cloud**

| Need | Azure | AWS | Google Cloud |
|---|---|---|---|
| Commands (one consumer) | Service Bus queues; sessions for order | SQS standard; SQS FIFO (`MessageGroupId`) for order; fair queues for tenant isolation | Pub/Sub with ordering keys |
| Integration events (fan-out) | Service Bus topics; Event Hubs | SNS → SQS fan-out (filter policies for topics); Amazon MSK | Pub/Sub topics (attribute filters); Managed Service for Apache Kafka |
| Kafka | Event Hubs Kafka endpoint; Confluent Cloud | Amazon MSK: Kafka 3.8–4.2; share groups on 4.2 Standard brokers, not Express; no share-group dead-letter topic (needs 4.4), so the store's quarantine is the only dead-letter record | Managed Kafka: Kafka 3.7.1, so no share groups |
| RabbitMQ | Self-hosted or marketplace | Amazon MQ for RabbitMQ: 4.2–4.3 only on `mq.m7g`; no streams | Self-hosted or marketplace |
| Delayed delivery hand-off | Service Bus scheduled messages | SQS `DelaySeconds` (≤ 15 min); longer delays stay in the store | Pub/Sub has none; the store schedules (Cloud Tasks as an optional hand-off, ≤ 30 days) |
| PostgreSQL | Azure Database for PostgreSQL | RDS and Aurora PostgreSQL | Cloud SQL for PostgreSQL, AlloyDB |
| SQL Server | Azure SQL Database, Managed Instance | RDS for SQL Server | Cloud SQL for SQL Server |
| NoSQL | Cosmos DB | DynamoDB | Spanner (deferred) |
| CDC for the relay | Cosmos DB change feed; Azure SQL CDC (fixed 20 s) | Aurora/RDS PostgreSQL (`rds.logical_replication`); RDS SQL Server CDC (`rds_cdc_enable_db`); DynamoDB Streams | Cloud SQL PostgreSQL (`cloudsql.logical_decoding`); AlloyDB (`alloydb.logical_decoding`); Cloud SQL SQL Server CDC (`gcloudsql_cdc_enable_db`) |
| Claim check | Blob Storage | S3 | Cloud Storage |
| Keys and secrets | Key Vault | KMS, Secrets Manager | Cloud KMS, Secret Manager |
| Workload identity | Managed identity | IAM roles (EKS Pod Identity or IRSA) | Workload Identity Federation |
| Hosting | AKS, Container Apps, Functions | EKS, ECS, Lambda (30 min max) | GKE, Cloud Run, Cloud Run functions |
| Telemetry (via OpenTelemetry) | Azure Monitor | CloudWatch and X-Ray (ADOT) | Cloud Trace and Monitoring |

**Rules that come from the providers' behaviour**

| Provider fact | Framework rule |
|---|---|
| Pub/Sub: a redelivered message on an ordering key redelivers every later message for that key, can delay other keys, and its dead-letter topic is best-effort and may lose order | The adapter never relies on Pub/Sub redelivery for ordered routes. A failing message is parked in the store and acknowledged, so the key keeps flowing at the broker. The framework keeps order with its own parked-key lane (section 7.10) |
| Pub/Sub: a failed publish blocks that ordering key until the publisher resumes | The relay resumes the key and re-sends from the outbox in sequence |
| Pub/Sub exactly-once: pull subscriptions only, same region, publish duplicates still possible | Used only as an optimisation; dedupe records stay the authority (section 7.14) |
| SQS FIFO: 5-minute dedupe window; ordered per message group; a group blocks while a message is in flight | Deduplication ID = message ID. Failing messages are parked in the store and deleted from the queue, so the group continues |
| SQS fair queues reduce noisy-neighbour effects on standard queues without ordering cost | The tenant is used as the message group ID on standard queues when tenancy is on |
| SNS FIFO delivers only to SQS; SNS default size 256 KiB (configurable to 1 MiB) | Ordered fan-out on AWS uses SNS FIFO → SQS FIFO. The claim-check threshold follows each topic's configured size |
| DynamoDB Streams: records from one transaction are not atomic and may interleave with others | The CDC relay groups outbox items by transaction ID it wrote itself, and never infers grouping from stream order |
| Aurora DSQL: no `SKIP LOCKED`, at most 3,000 modified rows per transaction | Not supported as a message store in version 1 |
| Datastream (Google) cannot write to Pub/Sub or Kafka | Not used as a relay; logical decoding or polling is used instead |
| Pub/Sub Lite shuts down on 31 January 2027 | No adapter |
| Eventarc: no ordering, 512 KB–1 MB events | Not a primary transport; reachable through Dapr if needed |
| Cloud Run stops CPU after a response unless instance-based billing is on | Relays and consumers on Cloud Run need instance-based billing and minimum instances, or run as a worker on GKE |
| Cloud KMS encrypts at most 64 KiB | Payload encryption always uses a local data key wrapped by the cloud key (envelope encryption) |

**Message size limits** (they set the claim-check threshold per transport):

| Transport | Limit |
|---|---|
| Pub/Sub | 10 MB data; 100 attributes |
| SQS | 1 MiB (since August 2025); 10 messages per batch |
| SNS | 256 KiB by default, configurable to 1 MiB |
| Service Bus | 256 KB Standard; Premium 1 MB by default, up to 100 MB over AMQP |
| Kafka | About 1 MB by default |
| Event Hubs | 1 MB |

**Database support**

| Database | Version 1 status | Transaction scope | Relay | Notes |
|---|---|---|---|---|
| PostgreSQL (incl. Aurora, AlloyDB, Cloud SQL, Azure) | Core | Database transaction | Signal, or CDC by logical decoding | Row-level security for shared tenancy; one replication slot per database |
| SQL Server (incl. Azure SQL, RDS, Cloud SQL) | Core | Database transaction | Signal, or CDC (5 s; 20 s on Azure SQL Database) | Row-level security for shared tenancy |
| EF Core over either | Core | The `DbContext` transaction | As above | The unit of work saves the `DbContext` |
| Cosmos DB (NoSQL API) | GA scope (stage 5) | Transactional batch in one logical partition | Change feed | Hierarchical partition key with tenant first |
| DynamoDB | GA scope (stage 5) | `TransactWriteItems` (100 items, 4 MB) | DynamoDB Streams | Tenant prefix in partition keys |
| MongoDB, SQLite | Deferred | Multi-document or database transaction | Change streams or polling | SQLite for edge gateways |
| MySQL, Spanner | Deferred | Database transaction; Spanner up to 80,000 mutations per commit | Binlog or polling; Spanner change streams | Added when a team needs them |
| Aurora DSQL | Not supported | — | — | See the rule above |

## 8. High performance and hyperscale

### 8.1 What "billions of transactions" means

| Load | Average | Peak (×5) | What it takes |
|---|---|---|---|
| 1 billion per day | ~11,600/s | ~58,000/s | T2–T3 configuration across a few dozen instances; data tier partitioned |
| 10 billion per day | ~116,000/s | ~580,000/s | T3–T4: CDC relay, offset checkpoints, sharded databases, cells |
| 1 billion per hour | ~278,000/s | ~1.4 million/s | T4: cells in several regions, Kafka-native streams for high-volume events |

No library makes a system handle billions of transactions; partitioned data and stateless scale-out do. The framework's job is to:

1. add near-zero cost per message,
2. scale linearly as data partitions and instances are added,
3. never introduce a central chokepoint (no shared broker connection, global lock or single relay),
4. degrade gracefully under overload instead of collapsing.

The outbox lives in each service's own database shard, so outbox throughput grows with the data tier rather than capping it.

### 8.2 Scale tiers

| Tier | Per service | E-commerce example | Configuration |
|---|---|---|---|
| T1 | ≤ 1k msg/s | Back-office, B2B portal | Defaults: signal + sweeper relay, inbox table, JSON |
| T2 | 1k–20k msg/s | Mid-size store, normal days | Partitioned outbox, sharded relays, batch consumers, Protobuf for hot routes |
| T3 | 20k–200k msg/s | Large retailer at peak | CDC relay, offset-checkpoint dedupe, key-parallel consumers, admission control, hot-SKU bucketing, sampled tracing, databases sharded by cell |
| T4 | 200k+ msg/s, multi-region | Marketplace peak day, clickstream | Cells per region, Kafka-native streams for high-volume events (best effort or idempotent aggregation), compact envelope, claim check |

Tier boundaries are planning estimates; the benchmark plan (section 8.8) validates them.

### 8.3 Local path

- No reflection or assembly scanning at runtime. Everything is wired by the generator.
- Behaviors are applied at compile time, so a route pays only for the behaviors that match it.
- The handler runs in the caller's DI scope; no scope is created per call.
- `ValueTask` end to end; synchronous completion does not allocate.
- Internal routes skip the authorization call.
- Telemetry checks `ActivitySource.HasListeners()` first; logging uses `LoggerMessage` source generation; metric tags are bounded.
- Native AOT and trimming are tested in CI.

At hyperscale the per-call nanoseconds matter less than what they cause: fewer allocations mean less garbage-collection pause at high request rates, AOT start-up means new instances take traffic within seconds during an autoscale burst, and a smaller memory footprint means more instances per node. The benchmarks measure those effects, not only call time.

### 8.4 Durable path

See the [flash-sale order path](diagrams/05-high-throughput-dataflow.html).

- **CDC relay at T3+.** Only the insert touches the hot database; no claim or mark-sent updates.
- **Batch claims (signal mode)** use `UPDLOCK, READPAST, ROWLOCK` on SQL Server and `FOR UPDATE SKIP LOCKED` on PostgreSQL.
- **Partitioned outbox.** Rows are sharded by a hash of the ordering key. Each shard has one lease, so relays scale out and per-key order holds.
- **Batch sends**: `ServiceBusMessageBatch`, Kafka producer batching with linger and compression, RabbitMQ publisher confirms in batches.
- **No re-serialization.** The payload is serialized once with pooled buffers (`IBufferWriter<byte>`, `ArrayPool<byte>`) and sent as stored.
- **Key-parallel consumers.** Different keys inside one partition are processed concurrently; per-key order is kept and offsets are committed up to the lowest unfinished message.
- **Batch handlers** commit one transaction per batch with a bulk dedupe write (table-valued parameter on SQL Server, `COPY` on PostgreSQL) or a single offset checkpoint.
- **Hot keys.** A per-key metric flags skew. Hot SKUs keep stock in N bucket rows.
  - A reservation takes from one bucket chosen by hash and falls back to the others.
  - When no single bucket has enough, it splits the quantity across buckets in one transaction.
  - So the sale is not serialized on one row lock, and it never reports a false out-of-stock.
  - A background job rebalances the buckets.
- **Cleanup by partition** (partition switch or drop) instead of large `DELETE` scans.

### 8.5 Overload and resilience

| Mechanism | Behaviour | Built on |
|---|---|---|
| Deadlines | Each synchronous request carries a deadline; expired work is dropped at admission and on nested calls. Durable messages do not inherit it (section 7.3) | `CallerContext` |
| Adaptive concurrency limit | Limits in-flight work per route from observed latency (gradient algorithm), instead of a fixed thread or connection count | Admission stage |
| Priority shedding | Under overload, `BestEffort` routes are rejected first, then `Normal`; `Critical` last. Callers get 503 with `Retry-After` | Admission stage |
| Rate limits | Per user, tenant or route; stops bots during a sale | `System.Threading.RateLimiting` |
| Circuit breakers, timeouts, hedging | On outbound calls (payment gateway, carriers) | `Microsoft.Extensions.Resilience` and, for HTTP hedging, `Microsoft.Extensions.Http.Resilience` (both on Polly v8) |
| Tenant fairness | Consumers use weighted fair queueing per tenant so one large seller cannot starve others | Consumer host |
| Bounded queues | Every in-memory buffer is bounded; full means backpressure on the broker, never unbounded memory | `Channel<T>` |

### 8.6 Cells and multi-region

- **Cells.** A cell is a full copy of the service stack serving a slice of customers (for example by customer ID hash). An `ICellRouter` hook routes requests and messages to the owning cell, so a failure stays inside one cell.
- **Envelope.** `originregion` and `cell` travel with every message. Replicated topics (MirrorMaker 2, Service Bus geo-replication) carry a loop guard so a message is never re-replicated back to its origin.
- **Ordering.** Per-key order is guaranteed within a region. Each ordering key has a home region; failover moves the home and resumes from the replicated position. Order is not guaranteed across the failover boundary for keys that were in flight.
- **Data loss on failover.** Cross-region replication of databases and brokers is asynchronous, so the recovery point equals the replication lag. Messages committed in the failed region but not yet replicated are delivered when that region recovers: late, not lost, unless the region's storage is destroyed. Zero loss across regions needs synchronous replication and its latency cost, and is a per-service decision.
- **Duplicates across regions.** Dedupe keys include the logical message ID, which survives replication, so a message replayed in another region is still recognised.
- **Shared resources.** Cells partition customer-owned data (carts, orders). Inventory is partitioned by SKU, not by cell, so orders from any cell reach it through messages.

### 8.7 Peak sale walkthrough

A flash sale drives 50 times normal traffic to one SKU:

1. **Edge.** Admission sheds `GetRecommendations` first. `PlaceOrder` is admitted up to the adaptive limit; excess gets 503 with `Retry-After`. Per-user rate limits stop bots.
2. **Orders.** Each order commits with its outbox row in the customer's database shard. Client retries hit the idempotency receipt, not a second order.
3. **Relay.** CDC streams outbox inserts to Kafka `orders` (key `OrderId`) without extra writes on the hot database.
4. **Inventory.** Key-parallel consumers reserve stock from the SKU's bucket rows with conditional updates, committing stock writes and the offset checkpoint in one transaction per batch.
5. **Payments.** The checkout saga sends `AuthorizePayment` over Service Bus. If the gateway slows, its circuit breaker opens and retries are scheduled; after 15 minutes the saga compensates and releases the stock.
6. **Operations.** Dashboards show shed rate by priority, oldest outbox age, consumer lag and the hot-key flag on the SKU.

### 8.8 Targets (hypotheses to prove)

| Track | Target |
|---|---|
| Local, warmed, internal route, no behaviors | ≤ 50 ns added mean versus a direct DI-resolved call; 0 B allocated |
| Local, three behaviors, synchronous completion | ≤ 120 ns added; 0 B allocated |
| Protected route, allow and deny | Within 10% of the fastest alternative with the same policy |
| Start-up and footprint | Publish JIT and AOT numbers at stage 1; set the gate from that baseline |
| T2: signal relay, one instance, batch 100 | ≥ 5,000 msg/s sustained; p99 producer commit to consumer commit ≤ 250 ms when healthy |
| T3: CDC relay | ≥ 50,000 msg/s per database shard |
| T3: Kafka consumer, offset checkpoint, batch 500 | ≥ 50,000 msg/s per instance for a simple handler |
| Overload | At 3× capacity, p99 of `Critical` routes stays within 2× of normal; `BestEffort` is shed first |
| Region failover | Traffic moves within the agreed recovery time; recovery point equals measured replication lag; 0 duplicate effects after the failed region recovers |
| Fault suite | 0 lost committed messages, 0 duplicate transactional effects, 0 unauthorized handler calls |

Method: BenchmarkDotNet with the memory diagnoser for local dispatch; a separate load harness for throughput, p95 and p99; chaos tests for overload and failover. Compare against direct calls, MediatR 15, Mediator, DispatchR, Wolverine and MassTransit on pinned hardware, SDK, runtime and GC settings. Publish raw results, with telemetry on and off.

## 9. Workload fit

| Workload | What matters | How Sinew fits | Use alongside |
|---|---|---|---|
| E-commerce (Amazon-style) | Checkout sagas, idempotency, peak traffic, hot SKUs, multi-region | Sections 6.4–6.6, 8.4–8.7 | A search engine, a cache, a payment gateway |
| Microservices on .NET | Event bus with outbox, contracts, local development | The event-bus and outbox role of reference architectures such as eShop; `Sinew.Aspire` wires Kafka, RabbitMQ, the Service Bus emulator and PostgreSQL for local runs and sends telemetry to the Aspire dashboard. The emulator caps messages at 256 KB and has no Entra ID, so claim-check and identity paths are tested against real Service Bus | Aspire |
| Streaming and event pipelines (Netflix-style) | Very high throughput, resilience, multi-region | Kafka adapter with offset checkpoints and key-parallel consumers; adaptive concurrency and deadlines; cells | A stream processor (Flink, Kafka Streams) for windowed joins and aggregations; Sinew is not a stream-processing engine |
| IoT | Millions of devices, telemetry firehose, edge gateways | Consumes from Event Hubs, Kafka or MQTT; compact envelope; best-effort or offset-checkpoint telemetry routes with idempotent aggregation; AOT ARM64 gateway builds with a SQLite store and durable-local store-and-forward; `Device` caller kind | An IoT broker (Azure IoT Hub, AWS IoT Core, EMQX) for device connections; Orleans for per-device state (digital twins) |
| AI | Streaming responses, long jobs, rate limits, large documents, agent tool governance | `IStreamQuery` for token streams; routes exposed as MCP tools with access policy, `Agent` caller kind and audit; behaviors for model rate limits (`Retry-After`), token budgets and response caching on `Microsoft.Extensions.AI`; claim check for documents; priority lanes for GPU work | Durable Task or Temporal for multi-step agent jobs |

## 10. Security

| Threat | Control |
|---|---|
| Unintended exposure | Routes are internal until bound. A bound route without `[Access]` fails the build (SNW0101). CI fails when access widens without CODEOWNERS approval |
| Over-privileged AI agents | A route is an agent tool only if its `[Access]` lists `CallerKinds.Agent`. MCP tool calls follow the MCP authorization spec (2026-07-28): the agent presents an OAuth 2.1 token issued for this service, through a resource indicator, and scoped to the user it serves. The service validates the audience and never passes that token through. Downstream calls use a separate token from token exchange (RFC 8693, or Microsoft Entra on-behalf-of). Agents never get the user's full privileges. New agent-callable routes show in the manifest diff |
| Forged caller or tenant | Identity comes only from the entry adapter (verified HTTP claims, transport workload identity, IoT broker device identity). Tenant in the envelope is checked against the receiving endpoint's scope |
| Confused deputy in nested calls | Explicit `CallerContext`; elevation through `AsSystem(reason)` only on routes that allow it, always audited |
| Cross-tenant access | Route policy plus `IResourceAuthorizer<T>`; idempotency and dedupe keys include tenant |
| Hostile payloads | Wire type resolved from the manifest allowlist; no type names on the wire; size and depth limits before deserialization; source-generated codecs |
| Forged producer on a shared topic | Per-transport identity (managed identity, RabbitMQ user per vhost, Kafka SASL with topic ACLs); optional JWS-signed envelopes with key rotation |
| Card data and personal data | Payment details never enter messages (tokens only); claim-check blobs are encrypted; `Microsoft.Extensions.Compliance.Redaction` for classified fields in telemetry |
| Unauthorized replay | Operator role scoped to tenant and route; replay passes the same contract checks; actor, reason and outcome audited |
| Supply chain | Pinned dependencies, signed packages, SBOM in the release pipeline |

At high message rates, consumer-side authorization decisions are cached per (workload identity, route, tenant) with a short lifetime, and batch handlers authorize once per batch.

## 11. Failure handling

| Failure | Expected behaviour | Owner | Support sees |
|---|---|---|---|
| Orders fails before commit | Order and outbox roll back together | Shopper app retries with the same idempotency key | Error response; no order |
| Duplicate `POST /orders` | Stored receipt returned after authorization; different payload → 409 | Framework | Idempotency hit metric |
| Flash-sale overload | `BestEffort` shed first; `Critical` admitted to the adaptive limit; 503 with `Retry-After` | Framework | Shed rate by priority |
| Hot SKU contention | Bucketed stock rows; key-parallel consumers | Inventory team | Hot-key metric |
| Database unavailable | Command fails; nothing staged | Caller | Error rate |
| Broker unavailable | Rows stay Ready; relay backs off | SRE | Oldest-outbox-age alert |
| Relay crashes after send, before mark | Lease expires; resent with same ID; consumer drops duplicate | Framework | Duplicate metric |
| Inventory crashes before commit | Redelivered; transaction retried | Framework | Retry metric |
| Inventory crashes after commit, before settle | Redelivered; dedupe record found; settled as duplicate | Framework | Duplicate metric |
| Payment gateway outage | Circuit opens; retries scheduled; saga compensates after timeout | Payments team | Circuit state, saga timeouts |
| Out of stock | `StockReservationFailed`; saga cancels the order | Framework | Cancellation reason metric |
| Lease or lock lost mid-handler | Handler cancelled; message redelivered | Framework | Lease-lost metric |
| Unknown type or version | Rejected before deserialization; quarantined | Operator | Quarantine reason `UnknownContract` |
| Consumer authorization denied | Quarantined, not retried | Security | Deny metric, quarantine reason |
| Retries exhausted | Quarantined with last error | Operator | Quarantine count alert |
| Region outage | Cell traffic fails over; ordered streams resume from the replicated position | SRE | Region health, failover events |

## 12. Operations

**Signals** (`ActivitySource` and `Meter`, OpenTelemetry messaging conventions): dispatch duration, admission shed rate by priority, denials, failures, outbox backlog and oldest age, relay send rate, consumer lag, hot-key skew, retries, duplicates, saga timeouts, quarantine count, lease losses. Trace context travels in `traceparent`; tracing is sampled per route.

**Alerts to start with:** oldest outbox row age, consumer lag, shed rate on `Critical` routes, quarantine growth, saga timeout rate.

| Symptom | Likely cause | Check | Next action |
|---|---|---|---|
| Outbox backlog growing | Broker down, relay stopped, slow claims | Oldest-age metric, relay logs | Restore broker; scale relay shards or switch to CDC |
| Consumer lag on one partition | Hot key | Hot-key metric | Bucket the key's data; check key-parallel settings |
| Stock reserved twice | Handler wrote outside the dedupe transaction (other database or external call) | Handler code | Use the same unit of work; pass a downstream idempotency key |
| Orders stuck in Stock reserved | Payment gateway down, saga waiting | Circuit state, saga timeout metric | Restore gateway; timeouts compensate automatically |
| Redelivery loop on one message | Handler longer than lock or poll interval | Lease-lost metric | Raise lock duration, batch, or move work out of the handler |
| Messages out of order | No `[OrderingKey]`, or transport lacks ordering | Startup capability report | Add the key; use partitions or sessions |
| `PlaceOrder` returning 503 at normal load | Concurrency limit too low or a slow dependency | Admission metrics, dependency latency | Fix the dependency; tune limits |
| Host refuses to start | A route needs a capability the transport lacks | Startup error text | Change transport or relax the requirement |
| Background job gets denied | No caller context set | Logs: caller kind | Create the scope with `CreateSystemScope(...)` |
| Quarantine spikes after deploy | New contract version emitted before readers updated | Quarantine reason codes | Deploy readers first, then redrive |

## 13. Testing

**For feature developers** (`Sinew.Testing`):

```csharp
await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());

var receipt = await host.SendAsync(new PlaceOrder(cartId, shipTo), caller: TestCaller.User(customerId));

host.Published<OrderPlaced>().Should().ContainSingle(e => e.OrderId == receipt.OrderId);

// Saga compensation
await host.DeliverAsync(new StockReserved(receipt.OrderId));
await host.DeliverAsync(new PaymentDeclined(receipt.OrderId, "InsufficientFunds"));

host.Sent<ReleaseStock>().Should().ContainSingle(c => c.OrderId == receipt.OrderId);
```

The test host uses the in-memory transport and store, runs the real pipeline (admission, access, validation, behaviors) and records published and sent messages.

- **Tracked activity.** `await host.ExecuteAndWaitAsync(() => host.SendAsync(...))` returns once every resulting message, local or in-memory, has been handled.
- **Controlled time.** Scheduled and recurring messages run on a fake `TimeProvider`: `host.Time.Advance(TimeSpan.FromHours(1))` fires the cart reminder.
- **Isolation.** `host.StubTransport("payments")` replaces one external transport while keeping the others real.
- **Unit tests.** `FakeDispatcher` records what a handler sends, publishes and schedules, for tests without a host.

**Conformance kit** (every transport and store adapter):

- Happy path, batch send and batch consume
- Kill relay after send; kill consumer after commit; expire leases
- Duplicate messages and concurrent duplicate API commands
- Ordering per key under key-parallel consumption (when advertised)
- Lock renewal on long handlers
- Hostile ingress: oversized, deep, unknown type, forged tenant
- Replay and redrive authorization

**Deterministic simulation** for the core state machines (lease and fence, offset watermark, saga transitions). A seeded simulator injects crashes, delays and reordering, and replays any failing seed exactly. Property-based tests check the invariants: no committed message lost, no effect applied twice, no saga in two states.

**Scale suite** (stage 5): T3 throughput, overload at 3× capacity, hot-key skew, region failover.

## 14. Packages

| Package | Contents | Who references it |
|---|---|---|
| `Sinew.Abstractions` | Message and handler interfaces, attributes; no dependencies. The `netstandard2.0` target contains message interfaces and attributes only | Contract and feature projects |
| `Sinew` | Dispatcher, pipeline, admission, `CallerContext`, generator and analyzers | Every service |
| `Sinew.AspNetCore` | `MapCommand`, `MapQuery`, `MapStream` (Server-Sent Events), ProblemDetails mapping, compile-time OpenAPI metadata, after-commit SignalR push | Web hosts |
| `Sinew.Messaging` | Envelope, outbox, dedupe, relay, consumer host, sagas, error actions, scheduling, recurring messages, local queues, keyed ordering, topics, quarantine operations | Services that publish or consume |
| `Sinew.Transport.*` | AzureServiceBus, EventHubs, RabbitMQ, Kafka, AmazonSqs (with SNS), GooglePubSub, Dapr, InMemory (with durable-local), PostgreSqlQueue, SqlServerQueue; Mqtt deferred | Hosts (chosen by config) |
| `Sinew.Cloud.*` | Azure, Aws, GoogleCloud: claim-check storage, key management (envelope encryption), secret and identity helpers, topology export | Hosts on that cloud |
| `Sinew.Interop.*` | MassTransit and NServiceBus envelope mappers | Services migrating from those frameworks |
| `Sinew.Hosting.Serverless` | Azure Functions and AWS Lambda hosting | Serverless services |
| `Sinew.Store.*` | SqlServer, PostgreSql, EntityFrameworkCore, CosmosDb, DynamoDb (each with CDC where supported); MongoDb and Sqlite deferred | Hosts |
| `Sinew.Codecs.*` | Protobuf, MessagePack, Avro | Hosts that need them |
| `Sinew.Workflows.*` | DurableTask, Temporal, Dapr | Services with long-running processes |
| `Sinew.AI` | MCP tool binding, `Microsoft.Extensions.AI` behaviors | Services exposing agent tools |
| `Sinew.Aspire` | Aspire hosting integration | AppHost projects |
| `Sinew.Testing` | Test host, in-memory transport, assertions | Test projects |
| `Sinew.Compat.MediatR` | MediatR-shaped interfaces for migration | Projects being migrated |
| `Sinew.Tool` | `dotnet sinew` with `manifest`, `diff`, `topology`, `explain`, `store` (migrations), `quarantine` and `schedule` commands | CI and operators |
| `Sinew.Testing.Conformance` | Transport and store conformance kits for adapter authors | Adapter test projects |

### 14.1 Target frameworks: .NET 10 and .NET 11

| Rule | Design |
|---|---|
| Targets | Runtime packages target `net10.0;net11.0`. `Sinew.Abstractions` also targets `netstandard2.0`, so message contracts can be shared with older services that only exchange messages over a transport, as `MediatR.Contracts` allows |
| One public API | The public API is identical on both targets and checked by a public-API analyzer per target. A consumer can move from .NET 10 to .NET 11 without code changes |
| Dependencies | `Microsoft.Extensions.*` 10.x on `net10.0` and 11.x on `net11.0`, chosen per target in the package |
| Source generator | One generator and analyzer assembly. It is built against the Roslyn version in the .NET 10 SDK, so it loads in both the .NET 10 and .NET 11 SDKs and Visual Studio 2026. Generated code uses only C# 14 features, so it compiles for both targets. It is tested under both SDKs |
| .NET 11 improvements | Used internally where they help without changing the API. The runtime-async improvements to `ExecutionContext` capture benefit the pipeline automatically, and benchmarks run on both targets. A message hierarchy is an abstract base contract whose derived contracts all live in the same compilation, so the generator knows every case. On .NET 11 the contract codec uses System.Text.Json's support for C# 15 union types and closed hierarchies, so such a hierarchy serializes polymorphically without hand-written `[JsonDerivedType]` lists. On .NET 10 the generator emits the equivalent polymorphism configuration in the source-generated serializer context |
| Differences on .NET 10 | The validation adapter uses the experimental API there (section 7.1). Closed-hierarchy contracts rely on the generated polymorphism configuration. Everything else behaves the same |
| CI matrix | Every pull request builds and tests both targets: unit tests, conformance kit, Native AOT publish and trimming warnings-as-errors. Benchmarks report results per target |
| Support | Both targets are supported until Microsoft ends support (November 2028 for both .NET 10 LTS and .NET 11 STS). .NET 12 LTS is added when released |

## 15. Choosing Sinew

### 15.1 Comparison

| Framework | Licence | In-process dispatch | Messaging and brokers | Sagas and workflows | Governance and security | Maturity | Best at |
|---|---|---|---|---|---|---|---|
| MediatR 13+ | RPL-1.5 or commercial; free Community tier under US$5M revenue | Reflection and scanning; no AOT | — | — | — | Very high | Simple in-process mediation |
| Mediator | MIT | Source-generated, AOT, very fast | — | — | — | Medium | Fastest local dispatch |
| DispatchR | MIT | DI-driven, low allocation | — | — | — | Low to medium | Lightweight local dispatch |
| Wolverine | MIT; CritterWatch monitoring add-on is commercial in production | Runtime or pre-generated code; AOT partial | Outbox and inbox; many transports | Sagas | No access manifest | Medium to high | One .NET stack for local and messaging; Marten event sourcing |
| MassTransit | v8 Apache-2.0, support ends 31 Dec 2026; v9 commercial (Massient), free without support under US$1M revenue | Mediator add-on | Outbox; many transports | State machines, routing slips | No access manifest | Very high | Enterprise .NET messaging |
| NServiceBus | RPL-1.5 or commercial; free for development and a limited Community edition | — | Outbox; many transports | Sagas with strong tooling | Commercial support | Very high | Regulated enterprise messaging with a support contract |
| Brighter | MIT | Command processor | Outbox and inbox; several transports | Limited | — | Medium | Command processor with messaging |
| Dapr | Apache-2.0 | — (sidecar API) | Pub/sub over many brokers; outbox | Dapr Workflow, actors | Sidecar-level access control | High | Polyglot microservices |
| Orleans | MIT | Virtual actors | Streams | Grain-based | — | High | Stateful per-entity scale (sessions, devices) |
| Temporal, Durable Task | MIT (the older Durable Task Framework is Apache-2.0) | — | — | Durable long-running workflows | — | High | Long-running orchestration |
| **Sinew (proposed)** | To decide | Source-generated, AOT, zero-allocation target | Outbox, CDC, offset checkpoints; transport SPI including Dapr | Lightweight sagas plus workflow integrations | Access manifest, schema gate, caller identity, agent tools | None yet | Governed, portable, high-performance .NET messaging with MediatR ergonomics |

Licences were checked against each project's licence file, NuGet page and vendor site on 5 December 2026. Licence terms change, so recheck them before a purchasing decision.

### 15.2 Where it is better, and where it is not

| Versus | Sinew is better at | The alternative is better at |
|---|---|---|
| MediatR | Licence, AOT and allocations, access control, messaging, governance | Familiarity and maturity (the compatibility package covers familiarity) |
| Mediator, DispatchR | Same speed tier plus messaging, sagas and governance | Smaller and simpler if you only need local dispatch |
| Wolverine | Compile-time wiring and Native AOT (verified for a listed set of packages), explicit interfaces instead of conventions, access and schema governance, per-key ordering with order-preserving retries, reviewed topics, hyperscale profile (section 15.6) | Maturity, transport and store breadth today, Marten event sourcing, richer HTTP endpoints |
| MassTransit, NServiceBus | No licence cost, local and messaging in one pipeline, governance | Years of production hardening, saga tooling, commercial support |
| Dapr | In-process typed contracts checked at build time, outbox atomic with the app's own database, no sidecar hop | Polyglot services and broker breadth; Sinew can use Dapr as a transport |
| Orleans, Temporal | — (different problems) | Per-entity state and long-running workflows; Sinew integrates with them |

### 15.3 Why an architect would choose it

1. **One governed model** for in-process and cross-service messages: who can call what (users, services, AI agents) is declared in code, reviewed in CI and enforced at runtime.
2. **Broker and store portability** with identical guarantees, proven by the conformance kit.
3. **Scales by configuration.** The same code runs a back-office app at T1 and a peak-sale checkout at T3–T4.
4. **Secure by default**: internal routes, explicit caller identity, allowlisted contracts, schema-compatibility gate.
5. **Cost.** No per-team licence; AOT density lowers compute.
6. **No lock-in.** Dapr, Orleans and Temporal plug in rather than compete.

### 15.4 Why a developer would choose it

1. Two files per feature and a MediatR-like API; a compatibility package for existing code.
2. Mistakes appear as build errors with fixes, not as runtime surprises.
3. The same handler interface for local and remote events.
4. A test host that runs the real pipeline without a broker, and Aspire for local infrastructure.

### 15.5 When to choose something else

| If you need... | Choose |
|---|---|
| Only fast local dispatch, nothing else | Mediator |
| Services in many languages sharing one messaging layer | Dapr (optionally with Sinew's Dapr transport for the .NET services) |
| Long-running, human-in-the-loop workflows | Temporal or Durable Task |
| Millions of stateful entities with in-memory state | Orleans |
| A commercial support contract today | NServiceBus or MassTransit v9 |
| Event sourcing on PostgreSQL now | Wolverine with Marten |

The main risk is that Sinew does not exist yet. The delivery gates (section 17) decide whether owning it is worth it.

### 15.6 Feature parity with MediatR and Wolverine

Checked against the MediatR 15 documentation and the Wolverine 6 documentation on 5 December 2026. ✓ = supported, ◐ = partly, ✗ = not supported. "Stage" is the delivery stage in section 17.

**In-process (mediator) features**

| Capability | MediatR 15 | Wolverine 6 | Sinew | Stage |
|---|---|---|---|---|
| Request/response, void requests, `Send(object)` | ✓ | ✓ `InvokeAsync` | ✓ `SendAsync`, `TrySendAsync` | 1 |
| Notifications with a publish strategy (sequential, parallel, custom) | ✓ | ◐ no strategy choice | ✓ `[PublishStrategy]`, custom `IEventPublisher` | 1 |
| Streams and stream middleware | ✓ | ◐ streams, local only | ✓ `IStreamQuery`, `IStreamBehavior` | 1 |
| Pipeline middleware | ✓ runtime, open generics | ✓ compiled at runtime or ahead of time | ✓ compiled at build time; filtered by generic constraint | 1 |
| Pre- and post-processing | ✓ | ✓ `Before`, `After` | ✓ before and after hooks | 1 |
| After-commit and finally hooks | ✗ | ✓ | ✓ | 3 |
| Exception handlers (fallback result) and exception actions | ✓ | ◐ error policies; HTTP `OnException` | ✓ | 1 |
| Polymorphic and open-generic handlers | ✓ with registration limits | ◐ no open-generic handlers | ✓ expanded at build time | 1 |
| Return values as outgoing messages | ✗ | ✓ cascading | ✓ optional pure handlers | 3 |
| Entity loading by attribute (`[Entity]`, 404 when missing) | ✗ | ✓ | ◐ before hook returning `NotFound`; no attribute loaders | — |
| Native AOT and trimming | ✗ | ◐ static mode, annotations still landing | ✓ | 1 |
| .NET 10 and .NET 11 | ✓ | ✓ | ✓ (section 14.1) | 1 |
| OpenTelemetry | ✗ | ✓ | ✓ | 1 |
| Access policy, caller identity, reviewable manifest | ✗ | ✗ | ✓ | 2 |

**Messaging features**

| Capability | MediatR 15 | Wolverine 6 | Sinew | Stage |
|---|---|---|---|---|
| Transactional outbox and inbox | ✗ | ✓ | ✓ | 3 |
| Partitioned sequential messaging | ✗ | ✓ slot-based: local, listener, sharded and global | ✓ per-key lanes, sharded publishing, shard leases, order-preserving retries | 3 local and consumer; 5 sharded and cluster-wide |
| Key-parallel processing within a Kafka partition | ✗ | ✓ | ✓ | 5 |
| Broadcast to a topic | ✗ | ✓ RabbitMQ, Kafka, NATS, MQTT; topics not reviewed | ✓ templates and runtime topics, declared and reviewed; Service Bus through subject filters | 4 |
| Broadcast to every instance | ✗ | ✓ | ✓ | 4 |
| Scheduled and delayed messages | ✗ | ✓ | ✓ plus cancellation in the business transaction | 3 |
| Recurring (cron) messages | ✗ | ✓ | ✓ | 3 |
| Request/reply between services | ✗ | ✓ | ✓ (discouraged) | 4 |
| Error actions: retry, cooldown, schedule, pause listener, circuit breaker, discard, fault events | ✗ | ✓ | ✓ | 3 |
| Durable and buffered local queues | ✗ | ✓ | ✓ | 3 |
| Each handler of an event isolated (own retries and dedupe) | ✗ | ✓ `Separated` | ✓ default | 3 |
| Batch handlers | ✗ | ✓ | ✓ | 3 |
| Consumer-side distributed rate limiting | ✗ | ✓ | ✓ | 5 |
| Business-key deduplication | ✗ | ✓ | ✓ | 3 |
| Claim check for large payloads | ✗ | ✓ | ✓ | 4 |
| Payload encryption | ✗ | ✓ | ✓ required for personal data by analyzer | 4 |
| Dead-letter browsing, replay, discard | ✗ | ✓ | ✓ access-controlled and audited | 3 |
| Sagas | ✗ | ✓ | ✓ lightweight; long workflows through Temporal or Durable Task | 3 |
| Multi-tenancy (tenant databases and brokers) | ✗ | ✓ | ✓ | 5 |
| Interop with MassTransit, NServiceBus, CloudEvents | ✗ | ✓ | ✓ | 4 |
| Serverless hosting | ✗ | ✓ | ✓ | Deferred |
| CDC relay, offset-checkpoint dedupe, admission and load shedding | ✗ | ◐ batched inbox writes; no CDC relay or admission stage | ✓ | 5 |
| Startup check of transport capabilities against route needs | ✗ | ◐ some startup validation | ✓ | 4 |
| Native transports | ✗ | ✓ about 15 | ◐ 10 native, covering Azure, AWS and Google (Service Bus, Event Hubs, RabbitMQ, Kafka, SQS/SNS, Pub/Sub, Dapr, database queues, in-memory, durable-local); MQTT deferred; others through Dapr | 4 |
| Message stores | ✗ | ✓ 8+ plus Marten and Polecat | ◐ SQL Server, PostgreSQL, EF Core; Cosmos DB and DynamoDB at stage 5; MySQL, MongoDB and Spanner deferred | 3–5 |
| Multi-tenancy models (shared with row-level security, schema, database, cell; mixed per tenant) | ✗ | ◐ database per tenant and conjoined | ✓ (section 7.13) | 5 |
| End-to-end idempotency (API, producer, broker, consumer, downstream calls, sagas, replay) | ✗ | ◐ inbox and logical dedupe; HTTP idempotency keys | ✓ (section 7.14) | 3 |
| Event sourcing | ✗ | ✓ Marten | ✗ integrate instead | — |
| HTTP endpoints | ✗ | ✓ Wolverine.HTTP, very rich | ◐ `MapCommand`, `MapQuery`, `MapStream` over ASP.NET Core minimal APIs | 2 |
| Testing: tracked activity, controlled time, stubbed transports | ✗ | ✓ | ✓ plus deterministic simulation | 3 |
| Diagnostics CLI | ✗ | ✓ | ✓ `explain`, manifest diff | 2 |

**What this means**

- **MediatR:** Sinew covers every MediatR feature. The compatibility package maps pre- and post-processors, exception handlers and actions, publish strategies and stream behaviors directly.
- **Wolverine, same features:** Sinew matches its messaging feature set, including partitioned sequential messaging and topic broadcast.
- **Wolverine, where Sinew does better:**
  - per-key lanes instead of shared slots, and retries that keep the order;
  - topics declared and reviewed in the manifest;
  - pipelines compiled at build time, with Native AOT for the verified packages;
  - open-generic handlers;
  - explicit interfaces that suit layered and Clean Architecture codebases (Wolverine's docs say it is not suited to them);
  - the hyperscale profile.
- **Wolverine, where it stays ahead:** transport and store breadth, event sourcing with Marten, richer HTTP endpoints, and years of production use. The design closes the breadth gap through the Dapr adapter and integrations rather than by rebuilding it.

**Nothing breaks at runtime either way.** Without a key, MediatR's licence check only logs warnings, so the case for replacing it is licence compliance plus governance, AOT and messaging. Wolverine is MIT-licensed, so the case for choosing Sinew over it is governance, AOT, portability and scale.

## 16. Migration

**From MediatR**

1. Optionally pin MediatR 12.5.0, the last Apache-2.0 release, while migrating.
2. Replace the MediatR package with `Sinew.Compat.MediatR`, and remove the assembly-scanning registration. These compile unchanged:
   - handlers, `IRequest<T>`, `IRequest`, `INotification`, `IStreamRequest<T>`;
   - `ISender`, `IPublisher`, `IMediator`;
   - `IPipelineBehavior`, `IStreamPipelineBehavior`, `IRequestPreProcessor`, `IRequestPostProcessor`;
   - `IRequestExceptionHandler` and `IRequestExceptionAction`, mapped to Sinew's exception handlers and actions;
   - `ForeachAwaitPublisher` and `TaskWhenAllPublisher`, mapped to the sequential and parallel publish strategies.
   
   Behaviors registered through `o.UseMediatRCompatibility(cfg => cfg.AddOpenBehavior(...))` keep MediatR's registration order; native behaviors use `order:`.
3. Fix analyzer findings. Check behavior order, notification publishing strategy and cancellation, which can differ.
4. Move routes to native interfaces and add `[Access]` as you expose them.

**From Wolverine, MassTransit or an existing outbox**

Keep the existing framework as the transport host through a bridge adapter while flows move one at a time. Each flow has exactly one owner of its outbox, dedupe, retries and settlement. Drain or transfer the backlog before moving a queue.

## 17. Delivery plan

| Stage | Deliverable | Evidence to advance |
|---|---|---|
| 1. Local core | Generator, analyzers, compatibility package with full MediatR parity (hooks, exception handlers, publish strategies, stream behaviors), `net10.0` and `net11.0` targets, Level 1 developer experience | Benchmarks against MediatR 15, Mediator, DispatchR on both targets; AOT sample on both; a developer new to the framework builds `GetProduct` in under 30 minutes |
| 2. Policy | `CallerContext`, `[Access]`, admission, ASP.NET Core binding, manifest tool, CI gate | Default-deny, bypass and cross-tenant tests; reviewers assess real manifest diffs |
| 3. Messaging core | Store interfaces, SQL Server and PostgreSQL, EF Core unit of work, sagas, in-memory, durable-local and database-queue transports, scheduling and recurring messages, local queues, error actions, keyed ordering (local and consumer), quarantine operations, conformance kit, test host | `PlaceOrder` → `OrderPlaced` → `ReserveStock` passes the fault suite on both stores |
| 4. Transports | Azure Service Bus, then Kafka (consumer and share groups), then RabbitMQ, Amazon SQS/SNS and Google Pub/Sub; cloud packages for Azure, AWS and Google Cloud; topics and broadcast, sharded publishing, claim check, encryption, interop mappers | Each adapter passes the conformance kit, including ordering and topic tests; T2 targets measured |
| 5. Hyperscale profile | CDC relay, offset checkpoints, key-parallel consumers, cluster-wide shard ownership, adaptive admission, consumer rate limiting, tenant databases, Cosmos DB and DynamoDB stores, cells | T3 benchmarks, overload and failover tests |
| 6. Pilot and release | The checkout slice (orders, inventory, payments saga) migrated | Peak-load rehearsal, developer feedback, support runbook, published benchmarks |

Kafka comes before RabbitMQ because it differs most from Service Bus (offsets instead of per-message settlement). If the transport interface survives both, RabbitMQ is low-risk.

**Exit ramp:** if the pilot shows Wolverine, MassTransit or Dapr already meets the messaging needs at acceptable cost, ship Sinew as core, policy and manifest, and put those frameworks behind the transport interface as a bridge adapter.

## 18. Scope, cost and operating model

### 18.1 Build, integrate, defer

The proposal has grown into a platform. To keep it affordable, the team builds only what makes it different and integrates the rest.

| Build (the differentiator) | Integrate (do not rebuild) | Defer until a team needs it |
|---|---|---|
| Source generator, analyzers, pipeline, admission | Transport breadth through the Dapr adapter | MQTT adapter; MongoDB and SQLite stores |
| Access policy, caller identity, manifest and CI gate | CDC through Debezium or native change feeds | Cells and multi-region support |
| Outbox, dedupe strategies, relay semantics, lightweight sagas | Long-running workflows through Temporal or Durable Task | AI package beyond the MCP binding |
| Transport SPI with Service Bus and Kafka adapters; conformance kit | Stream processing through Flink or Kafka Streams | Compact envelope, MessagePack codec |
| Test host, MediatR compatibility package | Per-entity state through Orleans | Serverless hosting, gRPC binding |
| Keyed ordering, topics, scheduling, error actions, quarantine operations | Event sourcing (Marten or another event store) | NATS, Kinesis and EventBridge adapters (Dapr covers them first); MySQL, MongoDB and Spanner stores |
| Multi-tenancy, end-to-end idempotency, AWS (SQS/SNS) and Google (Pub/Sub) adapters, cloud packages | | |

### 18.2 Cost estimate (rough)

| Stage | Duration | Engineers |
|---|---|---|
| 1. Local core | 1 quarter | 2–3 |
| 2. Policy | 1 quarter | 2 |
| 3. Messaging core and sagas | 2 quarters | 3–4 |
| 4. Transports | 1–2 quarters | 2–3 |
| 5. Hyperscale profile | 2 quarters | 3 |
| Steady state | Ongoing | 2–3 |

That is about 18–24 engineer-quarters to general availability, then 2–3 engineers to maintain it. Two additions raise it:
- Matching Wolverine's messaging feature set (section 15.6) adds about 4–6 engineer-quarters, mostly in stages 3 and 4.
- Supporting both .NET 10 and .NET 11 adds roughly 10% to test and release effort.
- Native AWS (SQS/SNS) and Google (Pub/Sub) adapters, the cloud packages and the tenancy models add about 2–3 engineer-quarters.

The realistic total is therefore 24–33 engineer-quarters. Compare it with three things: MediatR licences across all teams, MassTransit v9 or NServiceBus licences, and adopting Wolverine plus Mediator. Building is justified only if governance, hyperscale features and portability are needed across many teams. ADR-002 records the decision.

### 18.3 Operating model

- **Ownership.** A platform team owns Sinew, with an on-call rotation for framework defects.
- **Versioning.** Semantic versioning. Each release targets every .NET version Microsoft still supports, from .NET 10 on.
  - Sinew 1.x ships for `net10.0` and `net11.0`, both supported by Microsoft until November 2028.
  - .NET 12 is added in a minor release when it ships.
  - A target framework is dropped only in a major release, after Microsoft support for it ends.
- **Wire compatibility.** The envelope and store schemas are versioned separately from the packages. Every release reads the previous major version's messages, so services upgrade one at a time without draining queues.
- **Store schema.** Changes ship as idempotent scripts and EF Core migrations, and never require downtime.
- **Deprecation.** Announced one major version ahead, with analyzer warnings.
- **Documentation.** Docs, samples and the decision guide ship with every release.

### 18.4 Success metrics

| Metric | Target |
|---|---|
| In-scope services migrated off MediatR | 100% within four quarters of general availability |
| Messaging incidents (lost or duplicated effects) | Down 50% year on year |
| Time for a new developer to ship a Level 1 feature | Under 30 minutes |
| Checkout p99 at peak-sale rehearsal load | Within SLO |
| Licence spend avoided | Tracked against current quotes |

### 18.5 What to revisit as the system grows

- **Sagas:** move a saga to a workflow engine once it passes about five steps or needs human input.
- **Relay mode:** switch each service from signal mode to CDC when it crosses T2.
- **Cells:** add them only when the blast radius of a single-region failure becomes unacceptable.
- **Transport adapters:** choose native adapters or the Dapr bridge per transport, from conformance and performance data.
- **`PublishAsync`:** keep it covering both local and integration events, or split it, based on developer feedback.

## 19. Open decisions

| Decision | Evidence needed |
|---|---|
| Interceptors for call-site dispatch | Measured gain over generic static slots; IDE and incremental-build behaviour |
| Validation engine on .NET 10 | `Microsoft.Extensions.Validation` is experimental (ASP0029) on .NET 10 and stable but reshaped on .NET 11. Either keep the adapter over both (current design), or generate our own validators on .NET 10 only. Evidence: how much the experimental API changes in 10.0.x servicing |
| Internal-by-default for unbound routes | Security sign-off that in-process trust is acceptable |
| Lightweight sagas in the framework, or workflow engines only | Checkout pilot: saga code size and failure handling versus Durable Task |
| CDC implementation | Embedded logical decoding versus Debezium; operational cost |
| First NoSQL store | Which of Cosmos DB and DynamoDB the platform needs first |
| Native adapters or bridges per transport | Effort and conformance results for native Kafka versus Dapr or Wolverine bridges |
| `SendAsync` throws plus `TrySendAsync`, or results only | Developer feedback in stage 1 |
| Licence and ownership of Sinew itself | Platform team decision |
| Pure handlers (returned messages) as a second style | Developer feedback in stage 3; risk of two ways to do one thing |
| Default poison policy on ordered routes: park the key or skip and continue | Business owners per flow; incident data from the pilot |
| Topic templates on Kafka: header filtering or one topic per value | Subscriber read amplification versus topic count, measured in stage 4 |
| Attribute-based entity loading (Wolverine's `[Entity]`) | Whether before hooks are enough in the pilot |

---

## Appendix A. Changes from v0.2

| Area | v0.2 | v0.3 |
|---|---|---|
| Examples | Sales quote | E-commerce platform used throughout |
| Scale | ≥ 5,000 msg/s per relay | Scale tiers T1–T4; CDC relay; offset-checkpoint and idempotent-handler dedupe; key-parallel consumers; hot-key bucketing |
| Overload | Bounded channels | Admission stage: deadlines, adaptive concurrency, priority shedding, rate limits; resilience on outbound calls; tenant fairness |
| Multi-region | Not covered | Cells, region-aware envelope, loop guard, home region per ordering key |
| Sagas | Deferred | Lightweight `Saga<TState>`; Durable Task, Temporal and Dapr Workflow integrations |
| Stores | SQL Server, PostgreSQL | Plus Cosmos DB, DynamoDB (MongoDB and SQLite deferred) |
| Transports | Service Bus, Kafka, RabbitMQ, in-memory, durable-local | Plus Event Hubs, SQS/SNS, Pub/Sub, database queues, Dapr (MQTT deferred) |
| Payloads | Inline only | Claim check; compact envelope; MessagePack |
| AI | Not covered | MCP tools with access policy, `Agent` caller kind, `Microsoft.Extensions.AI` behaviors |
| Governance | Access diff | Plus schema-compatibility gate |
| Positioning | Comparison appendix | Section 15: where it wins, where it does not, when to choose something else |
| Principal review | — | Fixed offset-checkpoint correctness with key-parallel consumers; durable messages no longer inherit request deadlines; honest cross-region recovery point; late saga replies compensated; split hot-SKU reservations; added NFRs, scope, cost, operating model, success metrics and ADRs |
| Fact check (5 Dec 2026) | — | Licences checked at source. Added Kafka share groups (4.2+) and their dead-letter topic (4.4); RabbitMQ 4.3/4.4 native delays; the MCP 2026-07-28 authorization rules; Cosmos DB and DynamoDB transaction limits; real CDC latencies per store; `Microsoft.Extensions.Validation` experimental on .NET 10; interceptors stable |
| Feature parity (5 Dec 2026) | — | Checked against the MediatR 15 and Wolverine 6 docs. Added: routing, topics and broadcast (7.9); partitioned sequential processing (7.10, ADR-006, diagram 7); the full middleware model (7.11); scheduling, recurring messages, local queues, error actions, tenancy, encryption, interop, serverless and modular monolith (7.12); new analyzers; testing additions; the parity matrix (15.6); .NET 10 and .NET 11 multi-targeting (14.1); revised cost |
| Cloud, data and tenancy (5 Dec 2026) | — | Azure, AWS and Google Cloud building blocks and provider-driven rules (7.15), checked against provider docs; native SQS/SNS and Pub/Sub adapters; database support matrix; multi-tenancy models (7.13); end-to-end idempotency (7.14); cost revised to 24–33 engineer-quarters |
| Name (5 Dec 2026) | IntentDispatch | Sinew: packages `Sinew.*`, CLI `dotnet sinew`, configuration section `Sinew`, metrics `sinew.*`, database schema `sinew`, analyzer prefix `SNW`. Reasons and the candidates checked are in the implementation plan, section 2 |
| Documentation site (5 Dec 2026) | — | VitePress site under `docs/` (introduction, guide, technical design, reference; 89 pages). Writing it resolved: checkout saga guards; `[Access]` default includes `Workload`; SNW0101 scoped to HTTP, gRPC and MCP; SNW0003 for unhandled broadcasts; saga `NotFound` retry window and compensating form; commands return 200 by default; struct `Next` continuation; MongoDB, SQLite and MQTT marked deferred; native adapter count corrected to 10. Writer additions awaiting review are in `docs/_authoring/ASSUMPTIONS.md` |

## Appendix B. Architecture decision records

### ADR-001: Compile-time source generation for dispatch

**Status:** Proposed · **Deciders:** platform architecture group

**Context.** Dispatch runs on every request. MediatR uses reflection and assembly scanning; Wolverine generates code at runtime or ahead of time. Native AOT, start-up time and allocations matter at scale.

**Decision.** Generate closed invokers, DI registration and per-route pipelines at build time. No reflection or runtime code generation.

| Option | Performance | Native AOT | Debuggability | Build cost | Flexibility |
|---|---|---|---|---|---|
| **Source generation (chosen)** | Best | Full | Generated code is visible | Generator maintenance; incremental build cost | Behaviors and handlers fixed at compile time |
| Reflection with caching (MediatR) | Good after warm-up | Poor | Good | None | Runtime registration |
| Runtime code generation (Wolverine) | Very good | Partial | Generated code harder to inspect | Low | High |

**Consequences.** Mistakes surface at build time. Plugins must be compile-time references. The team must maintain an incremental generator and test it across IDEs.

### ADR-002: Build the governed core, integrate the rest

**Status:** Proposed · **Deciders:** CTO, platform architecture group

**Context.** Requirements span local dispatch, governance, messaging, sagas, hyperscale and broker portability. Section 18.2 estimates the cost.

| Option | Cost | Time to value | Governance | Hyperscale fit | Risk |
|---|---|---|---|---|---|
| A. Build everything | Highest | Slowest | Full | Full | Highest |
| **B. Build the core, integrate breadth (chosen)** | Medium | Medium | Full | Full, via integrations | Medium |
| C. Adopt Wolverine and Mediator, add a governance layer | Low | Fast | Partial (bolt-on) | Medium | Medium; two frameworks |
| D. Buy MassTransit v9 or NServiceBus | Licence | Fastest for messaging | None | Medium–high | Vendor lock-in; MediatR still to replace |

**Decision.** Option B: build the parts listed in section 18.1 and integrate Dapr, Debezium, Temporal or Durable Task, and Orleans for breadth.

**Consequences.** Lower build cost and faster maturity in the integrated areas. The framework depends on those projects' release cycles. The exit ramp (section 17) falls back to option C if the pilot does not justify B.

### ADR-003: Duplicate handling is pluggable per consumer

**Context.** An inbox row per message doubles consumer writes at T3; offset checkpoints only work on ordered logs; some handlers are naturally idempotent.

**Decision.** Three strategies (inbox table, offset checkpoint with completed-offset set, handler is idempotent), chosen per consumer, with the default set by scale tier.

**Consequences.** Throughput scales on Kafka without per-message rows. Each strategy needs its own conformance and simulation tests. A wrong choice (declaring a handler idempotent when it is not) causes duplicates, so the analyzer flags `HandlerIsIdempotent` on handlers that insert rows.

### ADR-004: Lightweight sagas in the framework, workflow engines for long processes

**Context.** Checkout needs short, compensating flows. Returns, fraud review and multi-day processes need timers, human steps and versioned workflows.

| Option | Fit for checkout | Fit for long processes | Cost |
|---|---|---|---|
| No sagas; workflow engine only | Heavy for a 4-step flow | Strong | Extra infrastructure for every service |
| Full saga engine in the framework | Strong | Weaker than dedicated engines | High build cost |
| **Lightweight sagas plus workflow integration (chosen)** | Strong | Strong, via Temporal or Durable Task | Medium |

**Consequences.** Saga handlers stay synchronous and testable. Teams need a clear rule for when to move to a workflow engine (section 18.5).

### ADR-005: Durable messages never inherit request deadlines

**Context.** Deadline propagation protects synchronous chains under overload. Carried into durable messages, it would drop business events such as `OrderPlaced` after an HTTP timeout.

**Decision.** Deadlines apply to synchronous dispatch only. Message types that expire declare it with `[Expires]`, and expired messages go to quarantine.

**Consequences.** No silent loss of business events. Time-sensitive messages must opt in explicitly.

### ADR-006: Per-key lanes with order-preserving retries for ordered routes

**Status:** Proposed · **Deciders:** platform architecture group

**Context.** Order lifecycle events, stock changes and saga messages must be processed in order per key, on transports with and without native per-key ordering. Wolverine hashes keys into a fixed number of slots.

| Option | Head-of-line blocking | Memory | Retry behaviour | Complexity |
|---|---|---|---|---|
| Fixed slots (hash mod N) | Unrelated keys in one slot block each other | Fixed | Redelivery can reorder unless the slot is blocked | Low |
| **Lane per active key, bounded (chosen)** | Only the same key waits | Bounded by `MaxActiveKeys`, idle lanes evicted | The key is parked until its message succeeds or the poison policy releases it | Medium |
| Native broker ordering only | Depends on the broker | None in the framework | Broker-specific | Low, but not portable |

**Decision.** Use native broker ordering when available. Otherwise use sharded publishing with leased shards. In every case, the consumer's keyed scheduler runs one lane per active key, and a failing message parks its key.

**Consequences.** A slow or failing order never delays other orders. A poison message can block its key until an operator acts, so ordered routes need an alert and a clear poison policy. The deterministic simulator covers rebalancing, parking and fencing.

## Appendix C. Glossary

| Term | Meaning |
|---|---|
| Route | One message type and its handler, with an ID, access level and bindings. Not an ASP.NET Core route |
| Binding | A way a route is reached from outside the process: an HTTP endpoint, a transport destination or an MCP tool |
| Caller context | Who is making the call (user, service, workload, system, agent or device), with tenant and deadline, set by the entry adapter |
| Manifest | The list of routes, access levels, schemas and bindings; diffed in CI |
| Outbox | Messages written in the business transaction and sent after commit |
| Inbox / offset checkpoint | Records of what a consumer has processed, written with its effects; stop duplicate effects |
| Relay | Worker that moves committed outbox rows to the transport, by claiming rows or tailing the change log (CDC) |
| Lease / fencing token | A time-limited claim on outbox rows, with a token that stops a stale worker from updating them |
| Saga | A process across services that reacts to events, sends commands and compensates on failure |
| Admission | The pipeline stage that drops expired work, limits concurrency and sheds low-priority work under overload |
| Cell | A full copy of a service stack serving a slice of customers, so failures stay contained |
| Claim check | Storing a large payload in blob storage and sending a reference |
| Quarantine | Messages that need an operator: poison, invalid or out of retries |
| Capability | Something a broker does natively (ordering, delay, dedupe); the framework covers what is missing |
| Scale tier | A named set of high-volume features (T1–T4) chosen in configuration |
