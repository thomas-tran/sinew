---
title: "Testing"
description: "Testing handlers and pipelines with Sinew.Testing, and testing your own store or transport with the conformance kit."
type: guide
area: testing
verified: 5457b84
---

# Testing

::: info Status
Built. Tested on .NET 10 and .NET 11: `TestHost`, `FakeDispatcher`, `TestCaller`, `MessageLog` in `Sinew.Testing`, and the conformance kit in `Sinew.Testing.Conformance`. Not built: any test host support for messaging (no clock control, no in-memory transport or store wiring, no `ExecuteAndWaitAsync`, `DeliverAsync`, `Scheduled<T>()`, `Quarantined()` or `Saga<T>()`), a tenant catalog in the host, and deterministic simulation.
:::

`Sinew.Testing` gives you three things. `TestHost` runs the real dispatch pipeline (admission, access, validation, behaviors, hooks) in memory and records every message dispatched through it. `FakeDispatcher` replaces the dispatcher when you test one handler on its own. `Sinew.Testing.Conformance` is a set of abstract test classes that a store or transport adapter derives from.

The examples use xUnit. `Sinew.Testing` depends on no test framework or assertion library.

## Quick start

<<< @/../tests/DocSamples.Tests/GettingStartedTests.cs#test-host{csharp}

<<< @/../tests/DocSamples.Tests/GettingStartedTests.cs#test-place-order{csharp}

`AddOrdersModule()` is generated for each module, so the test registers what production registers. Replace individual services (a payment gateway client, a clock) with normal registrations in the `services` argument.

## The test host

`TestHost.StartAsync(modules, configure?, services?)` builds a service provider with `AddSinew()`, the modules you register and your `services`, and returns the host. The host registers nothing else: it does not register messaging, a store or a transport.

| Member | What it does |
|---|---|
| `SendAsync(command or query, caller?, ct)` | Dispatches in a new scope as the given caller. The default caller is `TestCaller.System("test")`. An expected failure throws `DispatchFailedException` |
| `TrySendAsync(command or query, caller?, ct)` | The same, but returns a `DispatchResult` instead of throwing |
| `StreamAsync(streamQuery, caller?, ct)` | Dispatches a stream query. Failures surface from the first `MoveNextAsync` |
| `PublishAsync(event, caller?, ct)` | Publishes an event to its handlers |
| `Messages` | A `MessageLog` of what was dispatched, including by handlers |
| `Services` | The root `IServiceProvider`, for resolving the fakes you registered |

`MessageLog` has `Sent` (commands and queries), `Published` (events), and `SentOf<T>()` and `PublishedOf<T>()` to filter by type, in dispatch order.

Each call gets its own scope and caller, like a request. The host runs the generated pipeline, so a missing `[Access]`, a failing validator or a misordered behavior fails your test the way it would fail in production. Dispatch with `TrySendAsync` to assert on a failure:

<<< @/../tests/DocSamples.Tests/GettingStartedTests.cs#test-invalid{csharp}

## Testing access and tenants

Every protected route deserves an allow test and a deny test. `TestCaller` builds a caller of each kind:

| Method | Caller |
|---|---|
| `User(userId, tenant?)` | A user, optionally in a tenant |
| `Tenant(tenant, userId = "tenant-user")` | A user in the given tenant |
| `Service(serviceId)` | A service |
| `Workload(workloadId)` | A workload |
| `System(reason)` | The system |
| `Agent(agentId, actingFor)` | An agent acting for a user |
| `Device(deviceId)` | A device |
| `WithDeadline(caller, deadline)` | The same caller with a deadline |

The host does not model a tenant catalog: a tenant is a string on the caller. Test that one tenant cannot reach another's data by sending the same request as two `TestCaller.Tenant(...)` callers and asserting on what each sees.

## Unit tests with FakeDispatcher

For a handler tested on its own, inject `FakeDispatcher`. It records instead of dispatching:

<<< @/../tests/DocSamples.Tests/HandlersTests.cs#test-fake-dispatcher{csharp}

| Member | What it does |
|---|---|
| `Sent`, `Published` | What the handler dispatched, in order |
| `Returns<TMessage, TResult>(func)` | Sets the result for a command or query type |
| `ReturnsStream<TQuery, TItem>(func)` | Sets the items for a stream query type |
| `Strict()` | Makes a command or query that returns a result and has none set up throw. Without it the result is `default` |

## Testing messaging

The test host does not wire messaging. To test code that uses the outbox, the inbox or sagas, build the service provider yourself with `AddSinewMessaging` and the in-memory pieces: `UseInMemoryStore()` ([store contract and in-memory store](/guide/stores/message-store)) and `UseInMemoryTransport()` ([in-memory transport](/guide/transports/in-memory)). The in-memory transport records settlements and rejected messages for assertions, and takes its time from the `TimeProvider` you pass it, so a test that advances a fake clock controls redelivery.

`TestHost` cannot be combined with the consumer host: it replaces `IDispatcher` with a recording wrapper, and the host then fails every delivery because it needs the dispatcher that `AddSinew()` registers. To test a flow across services, build the provider yourself, call `UseHost()`, start the hosted services and poll the store for the outcome; test a single handler with `FakeDispatcher`. There is no helper that waits for a message to be consumed.

xUnit v3 on the .NET 10 SDK runs under Microsoft.Testing.Platform. If `dotnet test` reports that VSTest is not supported, set `"test": { "runner": "Microsoft.Testing.Platform" }` in `global.json`; the commands on this page (`--project`, `--solution`) need it.

## Conformance kit for adapter authors

A store or transport adapter is only as pluggable as the cases it passes. Derive a test class from the abstract class, implement the factory method and run it.

| Abstract class | You implement | What it covers |
|---|---|---|
| `StoreConformanceTests` | `CreateStoreAsync(FakeTimeProvider, ct)`, returning an empty store that reads the given clock | Outbox, inbox, saga and lease cases (CK-S01 to CK-S25). See [store contract](/guide/stores/message-store#conformance-kit) |
| `ReceiptStoreConformanceTests`, `RecurringStoreConformanceTests`, `QuarantineStoreConformanceTests`, `RetentionStoreConformanceTests` | `CreateStoreAsync(FakeTimeProvider, ct)` | The optional store capabilities. Derive the ones your store implements |
| `TransportConformanceTests` | `CreateTransportAsync(ct)`; optionally `RetryDelay` and `WaitAsync` for a fake-clock adapter | CK-T01 to CK-T06: envelope round trip, batch order, a message at the size limit, settlement, redelivery with a higher delivery count, and ordered subscriptions refused or delivered in send order |

The classes use xUnit's `IAsyncLifetime` with `ValueTask`, so the test project needs xUnit v3. The ordered-subscription case adapts to `TransportCapabilities.Ordering`: an adapter that declares `OrderingModel.None` must refuse the subscription.

Not covered by the transport kit: ordering under failure, lease renewal, scale-out, outage and hostile ingress. See [testing strategy](/design/testing-strategy) for what is and is not built, and [transport SPI](/design/transport-spi).

## Related

- [Sagas](/guide/sagas)
- [Access policy](/guide/security/access)
- [In-memory transport](/guide/transports/in-memory)
- [Transport SPI](/design/transport-spi)
- [Testing strategy](/design/testing-strategy)
