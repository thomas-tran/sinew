<p align="center"><img src="https://raw.githubusercontent.com/thomas-tran/sinew/develop/docs/public/sinew-logo.png" alt="Sinew" width="360"></p>

<h3 align="center">Build event-driven .NET services that are secure by default</h3>

<p align="center">
Commands, queries and events with access control on every route, events that survive a crash,<br>
and a reviewable record of who can call what. Wired at build time. No reflection, no licence keys.
</p>

<p align="center">
<a href="https://github.com/thomas-tran/sinew/actions/workflows/ci.yml"><img src="https://github.com/thomas-tran/sinew/actions/workflows/ci.yml/badge.svg?branch=develop" alt="CI"></a>
<a href="https://github.com/thomas-tran/sinew/blob/develop/LICENSE"><img src="https://img.shields.io/badge/licence-Apache--2.0-blue" alt="Apache-2.0"></a>
<img src="https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4" alt=".NET 10 and 11">
<img src="https://img.shields.io/badge/Native%20AOT-ready-2ea44f" alt="Native AOT ready">
<img src="https://img.shields.io/badge/status-preview-orange" alt="Preview">
</p>

<p align="center">
<a href="https://thomas-tran.github.io/sinew/">Documentation</a> ·
<a href="https://thomas-tran.github.io/sinew/introduction/getting-started">Get started</a> ·
<a href="https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md">What is built</a> ·
<a href="https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/v1-plan.md">Road to 1.0</a>
</p>

---

## Why Sinew

Every growing service runs into the same three questions. Sinew answers them in the framework, so each team does not have to.

- **Who is allowed to call this?** Each message declares its callers and policy. Users, services and AI agents are separate kinds of caller. The rule is enforced wherever the message comes from, and the full list is written to one file that CI checks on every pull request.
- **Did that event actually go out?** Events are saved in the same database transaction as your data and sent afterwards. A crash in between loses nothing, and the receiver records what it handled, so a resend runs the handler once.
- **Why did this only break in production?** A source generator writes the wiring at build time. A missing or duplicate handler is a compile error, startup does no scanning, and the same code publishes with Native AOT.

## A quick look

```csharp
// A message, who may send it, and its handler
[Access(Policy = "Orders.Place", Callers = CallerKinds.User | CallerKinds.Agent)]
public sealed record PlaceOrder(string Sku, int Quantity) : ICommand<OrderReceipt>;

public sealed class PlaceOrderHandler(Catalogue catalogue) : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) => /* ... */;
}

// Register and call. AddShopModule() is generated from your handlers.
services.AddSinew().AddShopModule();
var receipt = await dispatcher.SendAsync(new PlaceOrder("SKU-1", 2), ct);

// Test it as any caller, no server needed
await using var host = await TestHost.StartAsync(s => s.AddShopModule());
var result = await host.TrySendAsync(new PlaceOrder("SKU-1", 2), TestCaller.Service("nightly-job"));
Assert.Equal(FailureKind.Denied, result.Problem?.Kind);   // services may not place orders
```

Complete programs: [samples/GettingStarted](https://github.com/thomas-tran/sinew/tree/develop/samples/GettingStarted) (publishes with Native AOT) and [samples/OutboxShop](https://github.com/thomas-tran/sinew/tree/develop/samples/OutboxShop) (an order and its `OrderPlaced` event saved in one PostgreSQL transaction, then delivered once).

## What you get

**In-process dispatch**
- `SendAsync` and `PublishAsync`, plus `TrySendAsync` that returns expected failures (denied, invalid, not found, conflict) as values that map to HTTP problem responses.
- Commands, queries, events and streaming queries; pipeline behaviors and before, after and finally hooks; handler lifetimes; generic handlers.
- Zero bytes allocated per warmed dispatch, and a pipeline generated per message type.
- Build-time diagnostics for missing, duplicate or unusable handlers, and an analyzer with a code fix for blocking on async calls.

**Security and governance**
- Access rules on every route, caller kinds for users, services, workloads, devices and AI agents, and resource checks such as "does this customer own this order".
- A route manifest and the `sinew` CLI (`manifest`, `manifest check`, `explain`) so CI flags any change that widens access.
- Validation through `Microsoft.Extensions.Validation` or your own validators.

**Durable messaging (preview)**
- Transactional outbox: `PublishAsync` saves integration events in your transaction.
- A relay with fencing, so a paused relay cannot mark messages as sent after another takes over.
- An inbox that runs each message once and rejects a reused message ID with different content.
- Lightweight sagas with timeouts, and delayed delivery.
- PostgreSQL store and an in-process transport, with conformance test kits for writing your own.

**Integration**
- ASP.NET Core endpoints from messages (`MapCommand`, `MapQuery`) with caller identity from the request.
- Traces through `ActivitySource` and metrics through `Meter`, both OpenTelemetry-ready; `ILogger` through source-generated logging. Messaging traces are not built yet.
- An instruction file and `llms.txt` so AI coding assistants use the current API ([guide](https://github.com/thomas-tran/sinew/blob/develop/docs/guide/ai-assistants.md)).

## Measured, not promised

From this repository's tests and a local benchmark on one machine (Intel Core i7-10700K, .NET 10). The method and raw numbers are in [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md).

| Measure | Result |
|---|---|
| Memory allocated per warmed dispatch | 0 bytes (an allocation test enforces it in Release builds) |
| Time added over a direct call, no behaviors | about 38 to 52 ns |
| Time added by two pipeline behaviors | about 110 ns |
| Automated tests | 1,700+ on .NET 10 and .NET 11, including PostgreSQL integration tests |
| Line coverage of the core assemblies | at least 90% |

## Packages

| Package | Purpose |
|---|---|
| `Sinew` | Dispatcher, pipeline, source generator and analyzers in one reference |
| `Sinew.Abstractions` | Message, handler and caller contracts for shared libraries (also `netstandard2.0`) |
| `Sinew.Testing` | Test host, fake dispatcher and test callers |
| `Sinew.AspNetCore` | Endpoints from messages, caller identity from HTTP |
| `Sinew.Validation` | Validation through `Microsoft.Extensions.Validation` |
| `Sinew.Messaging` | Outbox, relay, inbox consumer, sagas, `AddSinewMessaging` |
| `Sinew.Store.PostgreSql` | PostgreSQL message store |
| `Sinew.Transport.InMemory` | In-process transport for development and tests |
| `Sinew.Testing.Conformance` | Test kits for custom stores and transports |
| `Sinew.Tool` | The `sinew` CLI for the route manifest |

Migration guides for teams coming from other dispatch and messaging libraries are in the [documentation](https://thomas-tran.github.io/sinew/introduction/choosing).

## Status

Sinew is in **preview** and not yet published to NuGet, so you reference it from source today. The core and the first messaging slice are built and tested. Version 1.0 is planned to add Azure Service Bus, an EF Core store, a consumer host, error handling with replay, batching, ordered processing per key, message encryption and an end-to-end sample on .NET Aspire. [What is built](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md) lists everything, including the limits, and is updated with every change.

## Build from source

```powershell
dotnet build -c Release
dotnet test --solution Sinew.slnx -c Release
```

The PostgreSQL integration tests need Docker. To run the docs locally: `npm --prefix docs ci; npm --prefix docs run dev`.

## Contributing, security and licence

See [CONTRIBUTING.md](https://github.com/thomas-tran/sinew/blob/develop/CONTRIBUTING.md) and [SECURITY.md](https://github.com/thomas-tran/sinew/blob/develop/SECURITY.md). Sinew is licensed under [Apache-2.0](https://github.com/thomas-tran/sinew/blob/develop/LICENSE), with no commercial dependencies.
