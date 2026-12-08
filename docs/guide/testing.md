---
title: "Testing"
description: "Testing handlers and pipelines with Sinew.Testing."
type: guide
area: testing
verified: af13b92
---

# Testing

::: warning Status: not yet verified
This page has not yet been verified against `src/Sinew.Testing`. `TestHost`, `FakeDispatcher`, `TestCaller` and `MessageLog` exist; members such as `DeliverAsync`, `Quarantined()` and `Scheduled<T>()` are not built. Examples that were not compiled were removed, and the steps without an example say so.
:::


`Sinew.Testing` gives you a test host that runs the real pipeline (admission, access, validation, behaviors, unit of work, sagas) on an in-memory transport and store, records every message it publishes, sends and schedules, and lets you control time. For handlers tested in isolation there is `FakeDispatcher`. Adapter authors get a conformance kit. This page covers all three, plus how the framework itself is tested with deterministic simulation.

The examples use xUnit; the library does not depend on a test framework or an assertion library.

## Quick start

<<< @/../tests/DocSamples.Tests/GettingStartedTests.cs#test-host{csharp}

<<< @/../tests/DocSamples.Tests/GettingStartedTests.cs#test-place-order{csharp}

`AddOrdersModule()` is generated for each module, so the test registers exactly what production registers. Replace individual services (a payment gateway client, a clock) with normal DI overrides inside the lambda.

## The test host

| Member | What it does |
|---|---|
| `TestHost.StartAsync(services, configure?)` | Builds the host with the in-memory store and transport. `configure` receives the same options as `AddSinew` |
| `SendAsync(message, caller:)` | Dispatches like `IDispatcher.SendAsync`, as the given caller. Default caller: `TestCaller.System("test")` |
| `ExecuteAndWaitAsync(action)` | Runs `action` and returns once every message it caused, local or in-memory, has been handled |
| `DeliverAsync(message)` | Delivers a message as if it arrived from a transport (caller kind `Workload`) |
| `Published<T>()`, `Sent<T>()`, `Scheduled<T>()` | Messages the host recorded, in order |
| `Quarantined()` | Quarantined messages with their reason code |
| `Time` | A fake `TimeProvider` (`Microsoft.Extensions.Time.Testing.FakeTimeProvider`) |
| `StubTransport(name)` | Replaces one named transport with a recording stub |
| `Services` | The host's `IServiceProvider`, for arranging data |

The host is cheap to start (no network), so use one per test. It runs the generated pipeline, which means a missing `[Access]`, a failing validator or a misordered behavior fails your test the same way it would fail production.

## Tracked activity

Most business flows cascade: `PlaceOrder` publishes `OrderPlaced`, a local handler awards loyalty points, a saga sends `AuthorizePayment`. `ExecuteAndWaitAsync` waits for the whole cascade inside the host:

> No compiled example is available for this step yet, so none is shown.

It times out after 30 seconds by default (`timeout:` parameter) and fails with the list of messages still in flight, which is usually enough to see where a flow stalls. Messages routed to a stubbed transport count as handled when they are sent.

## Controlled time

Scheduled messages, recurring messages, saga timeouts, idempotency windows, rate-limit buckets and deadlines all use `TimeProvider`. Advance it instead of sleeping:

> No compiled example is available for this step yet, so none is shown.

## Stub transports

Keep the in-memory transport for your own routes and stub the ones that leave the service:

> No compiled example is available for this step yet, so none is shown.

`payments.FailWith(new TransportUnavailableException())` makes the next send fail, so you can test that rows stay in the outbox and are retried.

## Testing sagas

Drive a saga by delivering the messages it handles, in the order you want to test, and assert on what it sends and publishes. Delivery uses the real saga store and optimistic concurrency.

> No compiled example is available for this step yet, so none is shown.

`host.Saga<CheckoutState>(orderId)` returns the current state (or `null` once the tombstone has expired) when you want to assert on it directly. Because saga handlers are synchronous and do no I/O, you can also unit test them without a host; see [sagas](/guide/sagas).

## Testing access and tenants

Every protected route deserves an allow test and a deny test. `TestCaller` builds callers of each kind:

> No compiled example is available for this step yet, so none is shown.

Cross-tenant leakage is the test to never skip in a multi-tenant service:

> No compiled example is available for this step yet, so none is shown.

The test host's in-memory tenant catalog accepts any tenant you use. Register specific tenant models or suspended tenants with `configure: o => o.Tenancy(...)` when you test tenant resolution.

## Quarantine and failure paths

> Not built: no compiled example exists, so none is shown.

To test retries, make a dependency throw and advance time past each backoff; `host.Quarantined()` shows the message once retries are exhausted.

## Unit tests with FakeDispatcher

For a handler tested on its own, inject `FakeDispatcher`. It records instead of dispatching:

<<< @/../tests/DocSamples.Tests/HandlersTests.cs#test-fake-dispatcher{csharp}

Configure results for sends with `dispatcher.Returns<GetProduct, ProductDto>(q => new ProductDto(q.Sku, "Kettle", 49m))`. Handlers written as [pure handlers](/guide/handlers/) that return `Handled<TResult>` need no fake at all: assert on the returned value.

## Running against real infrastructure

The test host can use a real store or transport, which is useful with Testcontainers for one or two integration tests per service:

> No compiled example is available for this step yet, so none is shown.

Keep most tests in memory; they run in milliseconds and cover the same pipeline.

## Conformance kit for adapter authors

A transport or store adapter is "pluggable" only if it passes the conformance kit in `Sinew.Testing.Conformance`. Derive from the suite and supply the adapter:

> Not built: no compiled example exists, so none is shown.

Cases run only when the adapter's `TransportCapabilities` advertise the feature (ordering cases need per-key ordering, lease cases need lease renewal). The suite covers:

- happy path, batch send and batch consume;
- kill the relay after send; kill the consumer after commit; expire leases;
- duplicate messages and concurrent duplicate API commands;
- ordering per key under key-parallel consumption;
- lock renewal on long handlers;
- hostile ingress: oversized, deeply nested, unknown type, forged tenant;
- replay and redrive authorization.

`StoreConformanceSuite` does the same for stores, including cross-tenant leakage tests for every store interface. See the [transport SPI](/design/transport-spi).

## Deterministic simulation

The framework's core state machines (relay lease and fence, offset watermark with completed-offset sets, saga transitions, keyed lanes and parking) are tested with a seeded simulator. It runs many virtual nodes in one process, injects crashes, delays, duplicate deliveries and reordering, and checks invariants after every step: no committed message lost, no effect applied twice, no saga in two states.

A failing run prints its seed, and replaying that seed reproduces the exact interleaving. Adapter authors can run the conformance kit under the simulator's fault injection by setting `SINEW_SIMULATION_SEED`. Details are in the [testing strategy](/design/testing-strategy).

## Related

- [Sagas](/guide/sagas)
- [Access policy](/guide/security/access)
- [In-memory transport](/guide/transports/in-memory)
- [Transport SPI](/design/transport-spi)
- [Testing strategy](/design/testing-strategy)
