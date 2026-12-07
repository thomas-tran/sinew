# Hosting

Sinew runs in any .NET generic host. This page covers three hosting shapes that need more than `AddSinew()`: local development with .NET Aspire, serverless hosting on Azure Functions and AWS Lambda, and a modular monolith where several modules share one process but keep their own stores.

## Aspire

::: warning Status
`Sinew.Aspire` and `WithSinewTopology()` are a design and are not built. What exists is the [Aspire shop sample](/guide/samples/aspire-shop), which starts PostgreSQL and Azurite and three Sinew services from a plain AppHost, with no Sinew hosting package. `AddSinewInstrumentation()` below is also not built: the sample subscribes with `AddMeter("Sinew")` and `AddSource("Sinew")`.
:::

`Sinew.Aspire` is a hosting integration for the AppHost project. It wires the infrastructure your services need (PostgreSQL, Kafka, RabbitMQ, the Service Bus emulator) and provisions the broker topology from each service's manifest, so `dotnet run` on the AppHost gives you a working e-commerce system.

### Quick start

```csharp
// Shop.AppHost/Program.cs
var builder = DistributedApplication.CreateBuilder(args);

var postgres   = builder.AddPostgres("pg").WithDataVolume();
var ordersDb   = postgres.AddDatabase("Orders");
var stockDb    = postgres.AddDatabase("Inventory");
var kafka      = builder.AddKafka("Kafka").WithKafkaUI();
var serviceBus = builder.AddAzureServiceBus("ServiceBus").RunAsEmulator();

builder.AddProject<Projects.Shop_Orders_Api>("orders")
       .WithReference(ordersDb).WithReference(kafka).WithReference(serviceBus)
       .WithSinewTopology();

builder.AddProject<Projects.Shop_Inventory_Worker>("inventory")
       .WithReference(stockDb).WithReference(kafka)
       .WithSinewTopology();

builder.Build().Run();
```

Aspire injects connection strings under the resource names, which match the `ConnectionStringName` values in each service's `Sinew` section (`Orders`, `Kafka`, `ServiceBus`). Nothing in the services changes between Aspire and production.

`WithSinewTopology()` reads the project's manifest and declares what it needs: Kafka topics and consumer groups, Service Bus queues, topics and subscriptions on the emulator resource, RabbitMQ exchanges and queues. This is the development-only provisioning path; production topology comes from `dotnet sinew topology`.

Add the instrumentation once in your ServiceDefaults project, and dispatches, relay sends and consumer spans appear in the Aspire dashboard:

```csharp
// Shop.ServiceDefaults/Extensions.cs, inside ConfigureOpenTelemetry
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSinewInstrumentation())
    .WithMetrics(m => m.AddSinewInstrumentation());
```

### Emulator limits

Local emulators are not production brokers. Know what they cannot test:

| Emulator | Limit | Consequence |
|---|---|---|
| Azure Service Bus emulator | Messages capped at 256 KB | Claim-check thresholds differ from Premium (up to 100 MB); test large payloads against real Service Bus |
| Azure Service Bus emulator | No Microsoft Entra ID; connection-string authentication only | Managed identity and per-transport identity are tested against real Service Bus |
| Azure Service Bus emulator | Entities declared up front; quotas on entity counts | Keep the development topology small; `WithSinewTopology()` declares only what the manifest lists |
| Kafka container | Single broker | Partition rebalancing and replication behaviour need a multi-broker cluster |
| Database containers | No CDC configuration by default | Use signal relay locally (T1 defaults) unless you are testing CDC |

Keep at least one pipeline stage that runs the integration tests against real cloud resources for the paths the emulators cannot cover.

## Serverless

::: warning Status
Serverless hosting is deferred in the delivery plan until a team needs it. The design below is what `Sinew.Hosting.Serverless` will provide.
:::

Azure Functions and AWS Lambda run no background services between invocations, so there is no long-running relay, consumer host or scheduler. Sinew adapts:

| Concern | Long-running host | Serverless host |
|---|---|---|
| Outbox relay | Background relay, signalled after commit | Flushed inline after commit, before the invocation returns |
| Recovery of unsent rows | Sweeper on a timer inside the host | A timer-triggered sweeper function, or CDC |
| Consuming messages | Consumer host with receive loops | One function per subscription, triggered by the platform |
| Scheduled and retried messages | Scheduler in the host | Evaluated by the sweeper function; resolution equals its interval |
| Recurring messages | Lease-based scheduler | Evaluated by the sweeper function |

### Azure Functions (isolated worker)

```csharp
// Program.cs
var builder = FunctionsApplication.CreateBuilder(args);
builder.Services.AddSinew(o => o.UseServerlessHosting());
builder.Build().Run();

// Functions.cs
public sealed class OrdersFunctions(IDispatcher dispatcher, IServerlessConsumer consumer, IOutboxSweeper sweeper)
{
    [Function("PlaceOrder")]
    public async Task<IActionResult> PlaceOrder(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "orders")] HttpRequest req,
        [FromBody] PlaceOrder cmd, CancellationToken ct)
    {
        var receipt = await dispatcher.SendAsync(cmd, ct);   // commit, then inline outbox flush
        return new AcceptedResult($"/orders/{receipt.OrderId}", receipt);
    }

    [Function("HandlePaymentEvents")]
    public Task HandlePaymentEvents(
        [ServiceBusTrigger("payment-events", "orders", Connection = "ServiceBus", AutoCompleteMessages = false)]
        ServiceBusReceivedMessage message, ServiceBusMessageActions actions, CancellationToken ct) =>
        consumer.HandleAsync(message, actions, ct);

    [Function("OutboxSweeper")]
    public Task Sweep([TimerTrigger("0 */1 * * * *")] TimerInfo timer, CancellationToken ct) =>
        sweeper.SweepOnceAsync(budget: TimeSpan.FromSeconds(50), ct).AsTask();
}
```

`AutoCompleteMessages = false` lets Sinew settle the message itself after the handler's transaction commits, which is what keeps deduplication correct.

### AWS Lambda

```csharp
public sealed class InventoryFunctions(IServerlessConsumer consumer, IOutboxSweeper sweeper)
{
    [LambdaFunction]   // SQS event source mapping with ReportBatchItemFailures enabled
    public Task<SQSBatchResponse> ReserveStock(SQSEvent evt, ILambdaContext context) =>
        consumer.HandleAsync(evt, context);

    [LambdaFunction]   // EventBridge Scheduler, every minute
    public Task Sweep(ILambdaContext context) =>
        sweeper.SweepOnceAsync(budget: context.RemainingTime - TimeSpan.FromSeconds(5), CancellationToken.None).AsTask();
}
```

The consumer returns partial batch failures, so one failing message in a batch of ten is retried alone.

### Timeouts

- **Inline flush budget.** The flush after commit is bounded by `Hosting:Serverless:FlushTimeout` (default 10 s). If the invocation ends first, the rows stay committed and the sweeper sends them. Nothing is lost; delivery is just later.
- **AWS Lambda.** Since November 2026, on-demand functions can be configured with a timeout of up to 30 minutes (previously 15) for asynchronous and event source mapping invocations, and Lambda Managed Instances allow up to 90 minutes for those invocation types. Synchronous invocations are also limited by the caller: API Gateway applies its own integration timeout. Set the SQS queue's visibility timeout well above the function timeout (AWS recommends at least six times), or messages are redelivered while still being processed. A handler that needs anything close to these limits does not belong in a message handler; split the work or use a [workflow](/guide/workflows).
- **Azure Functions.** The Consumption plan limits executions to 10 minutes; check the current limits of your plan. Service Bus lock renewal is handled by the trigger.

### Cold starts

Native AOT shortens cold starts, and Sinew has no reflection or runtime code generation, so AOT publishing works for the dispatcher and pipeline. Only the packages listed under [Native AOT and trimming](/introduction/target-frameworks#native-aot-and-trimming) are verified; check each other transport SDK's AOT support before relying on it.

## Modular monolith

A modular monolith keeps module boundaries without network hops: Orders, Inventory and Payments are separate projects with separate databases, deployed as one process. Sinew enforces the boundary at build time and connects modules with durable local queues, so extracting a module into its own service later is a configuration change.

### Declaring modules

```csharp
// Shop.Orders/AssemblyInfo.cs
[assembly: SinewModule("Orders")]

// Shop.Inventory/AssemblyInfo.cs
[assembly: SinewModule("Inventory")]
```

The generator emits `AddOrdersModule()` and `AddInventoryModule()` registration methods. The host gives each module its own store and routes integration events between them through the durable-local transport:

```csharp
builder.Services.AddOrdersModule().AddInventoryModule();

builder.Services.AddSinew(o =>
{
    o.Module("Orders",    m => m.UsePostgreSql(connectionStringName: "Orders"));
    o.Module("Inventory", m => m.UsePostgreSql(connectionStringName: "Inventory"));

    o.AddTransport("local", t => t.UseDurableLocal());
    o.Route("orders.*").To("local");
    o.Route("inventory.*").To("local");
});
```

`OrderPlaced` commits with the order in the Orders database, then the durable-local transport delivers it to Inventory's `ReserveStock` handler, which commits its stock change and dedupe record in the Inventory database. The same guarantees as between services, without a broker. To extract Inventory later, change `"orders.*"` to a Kafka transport; no feature code changes.

### SNW0501

Modules talk through routes they expose and events they publish, never through each other's internal routes:

```csharp
// In Shop.Orders
await dispatcher.SendAsync(new AdjustStockLevel(sku, -1), ct);
// SNW0501: 'Shop.Inventory.AdjustStockLevel' is internal to module 'Inventory' and cannot be called from module 'Orders'.
// Fix: expose it with [Access], or publish an event that Inventory handles.
```

Exposing a route to other modules is an `[Access]` declaration like any other, so it appears in the manifest and in review. An in-process call from another module keeps the original caller context.

## Related

- [Observability](/guide/observability)
- [In-memory and durable-local transports](/guide/transports/in-memory)
- [Azure](/guide/cloud/azure)
- [AWS](/guide/cloud/aws)
- [Diagnostics CLI](/guide/diagnostics)
- [Workflows](/guide/workflows)
