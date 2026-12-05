# In-memory and durable-local

Two transports keep messages inside one process. The **in-memory** transport is for tests and local runs: it has every capability and no durability. The **durable-local** transport delivers messages to handlers in the same process through the outbox, so they survive restarts. Use durable-local for durable [local queues](/guide/messaging/local-queues), modular monoliths and edge store-and-forward; use in-memory with `TestHost` and on developer laptops.

## Quick start

In-memory on a laptop, replacing Kafka and Service Bus:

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

Durable-local for loyalty points inside the Orders service:

```csharp
[LocalQueue("loyalty", Ordered = true, MaxParallelism = 16, Mode = LocalQueueMode.Durable)]
public sealed class AwardLoyaltyPoints(LoyaltyDb db) : IEventHandler<OrderConfirmed>
{
    public async ValueTask HandleAsync(OrderConfirmed evt, CancellationToken ct)
    {
        // add points; runs after the order commits, survives restarts
    }
}
```

No transport configuration is needed for durable local queues; the framework registers the durable-local transport when a handler declares `Mode = LocalQueueMode.Durable`. You can also name it explicitly:

```csharp
o.AddTransport("local", t => t.UseDurableLocal());
o.AddTransport("test",  t => t.UseInMemory());
```

## Comparison

| Aspect | In-memory | Durable-local |
|---|---|---|
| Survives a process crash | No | Yes |
| Needs a store | No | Yes (the service's own store) |
| Crosses process boundaries | No | No |
| Delivery | Direct hand-off to consumers | Outbox row, then relay to in-process consumers |
| Dedupe | Not needed in tests; inbox if a store is configured | Inbox in the same store |
| Typical use | `TestHost`, laptops, demos | Order emails, loyalty points, module-to-module events |

Neither is the same as a **buffered** local queue (`Mode = LocalQueueMode.Buffered`), which is a bounded in-memory channel with back pressure and no outbox. Buffered queues lose messages on a crash and suit work like enriching clickstream before export.

## In-memory transport

### Capabilities

The in-memory transport advertises every capability: per-key ordering across consumers, delay, dedupe, dead letters, lease renewal, broker-side filtering, and no size limit. This means startup capability checks never fail against it, which is why production-shaped integration tests also run the startup checks against the declared production providers (see [transports](/guide/transports/#testing)).

### With TestHost

`TestHost` uses the in-memory transport and in-memory store by default, and runs the real pipeline (admission, access, validation, behaviors):

```csharp
await using var host = await TestHost.StartAsync(s => s.AddOrdersModule());

await host.ExecuteAndWaitAsync(() => host.SendAsync(new PlaceOrder(cartId, shipTo)));
host.Published<OrderPlaced>().Should().ContainSingle();

host.Time.Advance(TimeSpan.FromHours(1));
host.Sent<SendCartReminder>().Should().BeEmpty();   // cancelled when the order was placed
```

- `ExecuteAndWaitAsync` returns once every resulting message, local or in-memory, has been handled.
- `host.Time` is a fake `TimeProvider`, so scheduled messages and saga timeouts fire when you advance it.
- `host.StubTransport("payments")` replaces one transport while others stay as configured.
- `host.Quarantined()` lists messages that ended in quarantine.

### Options

| Key | Default | Meaning |
|---|---|---|
| `Capacity` | Unbounded in tests; `10000` per destination otherwise | Bounded channel size; full means back pressure on the relay |
| `SimulateLatency` | None | Adds a delay per delivery, to surface ordering assumptions in tests |

## Durable-local transport

### How it works

1. The handler's unit of work commits business rows and the outbox row for `OrderConfirmed`.
2. The relay reads the row and hands it to the local consumer for each subscribed handler.
3. Each handler runs as an independent consumer with its own dedupe record, retries and quarantine. A failing email handler never re-runs the loyalty handler.
4. On a crash, rows not yet processed stay in the outbox and are delivered after restart.

### Ordering and parallelism

`Ordered = true` gives keyed lanes: one in-flight message per ordering key, up to `MaxParallelism` keys at once. The key comes from the usual resolution order (explicit, `[OrderingKey]`, global rule, saga correlation). Retries park the key, as on every ordered route. See [partitioning](/guide/messaging/partitioning).

### Scaling out

Durable-local delivers to the instance whose relay claims the row. With several instances, work spreads across them through the relay's leases and shards; each message is still processed once per handler. It never sends to other services; route to a broker for that.

### Modular monolith

Modules in one process keep separate stores and talk through durable local queues. Analyzer SNW0501 fails the build when one module calls another module's internal route; publishing an integration event that another module consumes through durable-local is the supported path. Splitting a module into its own service later means adding a broker route for that event family.

### Edge store-and-forward

An edge gateway with a SQLite store uses durable-local for its own processing and a broker or MQTT route for uplink. Messages committed while offline stay in the outbox and are forwarded with their original IDs when the connection returns. See [MQTT](/guide/transports/mqtt).

### Options

| Key | Default | Meaning |
|---|---|---|
| `PollingInterval` | `00:00:01` | Sweeper interval; the relay is signalled after each commit, so this is only a backstop |
| `Retention` | Store default | How long processed rows are kept |

Per-queue settings (`MaxParallelism`, `Ordered`, `[Timeout]`, error policy) are set on `[LocalQueue]` and in `o.Errors`.

## Failure behaviour

| Failure | In-memory | Durable-local |
|---|---|---|
| Process crash | Undelivered messages lost | Delivered after restart |
| Handler throws | Error policy applies; quarantine in memory | Error policy applies; retry scheduled in the store; quarantine in the store |
| Consumer slower than producer | Back pressure when the channel is full | Outbox backlog grows; oldest-outbox-age alert |

## Limits

| Limit | Value |
|---|---|
| Scope | One process |
| Durability | None (in-memory); the store's durability (durable-local) |
| Message size | Unbounded (in-memory); store-bound (durable-local) |

## Related

- [Local queues](/guide/messaging/local-queues)
- [Testing](/guide/testing)
- [Durability](/guide/durability/)
- [Hosting](/guide/hosting)
- [Transports overview](/guide/transports/)
