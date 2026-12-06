<p align="center"><img src="https://raw.githubusercontent.com/thomas-tran/sinew/develop/docs/public/sinew-logo.png" alt="Sinew" width="360"></p>

# Sinew

Sinew is a .NET library for dispatching commands, queries and events through a typed pipeline that a Roslyn source generator writes at build time. It is a drop-in style replacement for MediatR-like in-process dispatch, and the foundation for durable messaging (outbox, sagas, transports) described in the design.

> **Status: the local core is implemented, and a first slice of durable messaging works end to end.** `PublishAsync` of an integration event stages it in the outbox in your PostgreSQL transaction, a relay sends it and a consumer handles it once. The only transport is in-process, there is no consumer host yet, and most of the messaging design (error policies, scheduling API, batching, partitioning, encryption, brokers) is **not built**. See [what is built and what is not](docs/engineering/stages.md).

## What stage 1 gives you

- `IDispatcher` with `SendAsync` (throws on expected failure), `TrySendAsync` (returns a `DispatchResult<T>`) and `PublishAsync`.
- A fixed pipeline: admission (nesting depth, caller deadline), access guard (fails closed), validation, resource authorization, behaviors, before/after/finally hooks, handler.
- Handlers, validators, hooks and behaviors are found and registered by a source generator: no assembly scanning, no reflection on the dispatch path, Native AOT compatible.
- Build-time diagnostics (`SNW0001` no handler, `SNW0002` two handlers, `SNW0003` type the generated code cannot reach, `SNW0005` singleton handler with a scoped dependency, `SNW0007` generic handler that cannot be closed, `SNW0011` and `SNW0012` invalid `[Use]` behavior).
- Telemetry: an `ActivitySource` and a duration histogram, both free when nothing listens.
- `Sinew.Testing`: `TestHost`, `FakeDispatcher` and `TestCaller`.

## Example

```csharp
public sealed record PlaceOrder(string Sku, int Quantity) : ICommand<OrderReceipt>;

public sealed class PlaceOrderHandler(Catalogue catalogue) : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) => /* ... */;
}

services.AddSinew().AddShopModule();      // AddShopModule() is generated from the handlers in the Shop project

var receipt = await dispatcher.SendAsync(new PlaceOrder("SKU-1", 2), ct);
```

A complete program is in [samples/GettingStarted](samples/GettingStarted), and it publishes with Native AOT.

## Durable messaging (preview)

Mark an event with `IIntegrationEvent` and `[Message("orders.order-placed", Version = 1)]`, register a store, a transport and its contract with `services.AddSinewMessaging(...)`, and call `PublishAsync` inside the transaction that holds your business writes. [samples/OutboxShop](samples/OutboxShop) places an order and publishes `OrderPlaced` in one PostgreSQL transaction; a test runs it. The page [publishing integration events](docs/guide/messaging/publishing-integration-events.md) lists what fails how and the limits, and [ADR M1](docs/adr/M1-dispatcher-to-outbox.md) records the API decisions. The sample is not published with Native AOT; that has not been checked.

## Packages

| Package | Purpose |
|---|---|
| `Sinew.Abstractions` | Message, handler, dispatcher and caller contracts for libraries |
| `Sinew` | Dispatcher, pipeline and the source generator (shipped as an analyzer) |
| `Sinew.Testing` | Test host, fake dispatcher and test callers |
| `Sinew.Messaging` | Envelope, contract allowlist, outbox stager and relay, consumer with inbox, lightweight sagas, in-memory store, `AddSinewMessaging` |
| `Sinew.Store.PostgreSql` | PostgreSQL message store (Npgsql) and `UsePostgreSql` |
| `Sinew.Transport.InMemory` | In-process transport for tests and development |

Targets: `net10.0` (LTS) and `net11.0` when the .NET 11 SDK is installed. `Sinew.Abstractions` also targets `netstandard2.0`. Nothing is published to NuGet yet.

## Measured so far

These come from this repository's tests and a local benchmark on one machine (Intel Core i7-10700K, .NET 10.0.15). They are results, not guarantees.

- A warmed local dispatch allocates **0 bytes** on `net10.0` (allocation gate, Release builds).
- The design target of at most 50 ns added over a direct call is met for a dispatch with no behaviors (about 38 to 52 ns across runs, so with little margin) and **not met** with behaviors: two behaviors add about 110 ns. The benchmark and its numbers are in [stage status](docs/engineering/stages.md).
- Coverage of the four source assemblies is at least 90% of lines and 85% of branches.
- The tests also pass on `net11.0` (SDK 11.0.100), and CI passes on Linux and Windows, but .NET 11 is not supported yet: benchmarks and Native AOT have only been run on .NET 10.

## Build and test

```powershell
dotnet build -c Release
dotnet test --solution Sinew.slnx -c Release
```

Documentation: `npm --prefix docs ci; npm --prefix docs run dev`. The architecture and per-component designs are under [docs](docs/README.md).

## Contributing and security

See [CONTRIBUTING.md](CONTRIBUTING.md) and [SECURITY.md](SECURITY.md). Licensed under [Apache-2.0](LICENSE).
