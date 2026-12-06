# Events

An event records that something happened. Today Sinew has one kind: the **local event** (`IEvent`), which stays inside the process and runs its handlers in the publisher's call. Integration events (`IIntegrationEvent`), which go through an outbox to other services and run each handler as an independent consumer, are designed but not built; they are described under [Planned, not yet available](#planned-not-yet-available).

Every C# block on this page comes from `samples/DocSamples` (compiled in CI) or `tests/DocSamples.Tests` (run in CI).

## Quick start

A command handler publishes an event, and other parts of the service react in the same call:

<<< @/../samples/DocSamples/Events.cs#quick-start{csharp}

`PublishAsync` returns after every handler has run. The publisher does not need to know who listens.

## What happens on `PublishAsync`

1. The dispatcher checks that the scope has a caller and that the caller may publish the event (see [restricting who may publish](#restricting-who-may-publish)).
2. It looks up the handler list the generator built at compile time. The list includes handlers of a base type or interface of the event.
3. It runs the handlers with the event's publish strategy, by default one after another.
4. `PublishAsync` returns when all handlers have finished, or throws if a handler failed.

Local events have no outbox, no retries and no dedupe. If the process crashes halfway, nothing remembers to run the rest. Publishing a local event does not need a `[Message]` name.

### Zero handlers

Publishing a local event with no handlers is valid and does nothing, as long as a caller is set. A publish with no caller fails with `no-caller-context` whether or not anything listens.

<<< @/../samples/DocSamples/Events.cs#no-handlers{csharp}

<<< @/../tests/DocSamples.Tests/EventsTests.cs#test-no-handlers{csharp}

### Restricting who may publish

`[Access]` on an event type applies to its route in the same way as on a command: callers whose kind is not allowed, or that the policy refuses, get a `Denied` failure and no handler runs. An event with no `[Access]` is internal and needs only a caller.

<<< @/../samples/DocSamples/Events.cs#restricted{csharp}

<<< @/../tests/DocSamples.Tests/EventsTests.cs#test-restricted{csharp}

### Nested events

A handler may publish further events or send commands. They run in the same scope, with the same caller. Each level counts towards `SinewOptions.MaxNestingDepth` (default 16), which stops a handler that publishes its own event. Keep chains short: an event that triggers an event that triggers a command is hard to follow in a stack trace.

## Publish strategies

The publish strategy decides how a local event's handlers run. Set it per event with `[PublishStrategy]`, or for every event without the attribute with `SinewOptions.DefaultPublishStrategy`:

```text
services.AddSinew(o => o.DefaultPublishStrategy = PublishStrategy.Parallel);   // default: Sequential
```

| Strategy | Runs handlers | On failure | DI scope | MediatR equivalent |
|---|---|---|---|---|
| `Sequential` (default) | One at a time, in full type name order | Stops at the first exception and rethrows it as it is | The publisher's scope | `ForeachAwaitPublisher` |
| `Parallel` | All at once | Waits for all, then throws an `AggregateException` of every failure | A child scope per handler, with the caller copied | `TaskWhenAllPublisher` |

A custom publisher (`IEventPublisher`) is designed and not built.

### Sequential

Sequential is the default because it is the safest: handlers share the publisher's DI scope, so a scoped `DbContext` is the same instance for all of them. The order is deterministic: handlers are ordered by the full name of the handler type. Here `RecalculateCartTotals` runs before `RecordCartActivity`, and `RecalculateCartTotals` publishes a further event:

<<< @/../samples/DocSamples/Events.cs#sequential{csharp}

<<< @/../tests/DocSamples.Tests/EventsTests.cs#test-sequential{csharp}

There is no `[Order]` attribute. To control the order, name the types accordingly, or better, do not depend on the order: if handler B needs handler A's result, merge them, or have A publish a second event that B handles.

### Parallel

Parallel runs handlers concurrently, so total time is the slowest handler instead of the sum. Each handler gets its own DI scope, because scoped services such as `DbContext` are not thread-safe. Everything the handlers share (here the cache and the store) must be thread-safe.

<<< @/../samples/DocSamples/Events.cs#parallel{csharp}

Use parallel for independent, read-mostly or cache-warming work.

## Failure behaviour

| Strategy | Failure | Result |
|---|---|---|
| Sequential | A handler throws | Remaining handlers are skipped; the original exception reaches the publisher |
| Parallel | One or more handlers throw | All handlers finish; an `AggregateException` with every failure reaches the publisher |
| Either | The caller's token is cancelled | `OperationCanceledException` |

Catch both exception types when the strategy can change. The shapes:

<<< @/../samples/DocSamples/Events.cs#sequential-failure{csharp}

<<< @/../tests/DocSamples.Tests/EventsTests.cs#test-sequential-failure{csharp}

<<< @/../samples/DocSamples/Events.cs#parallel-failure{csharp}

<<< @/../tests/DocSamples.Tests/EventsTests.cs#test-parallel-failure{csharp}

Without a unit of work there is nothing to roll back: a handler that already wrote data keeps what it wrote.

## Testing

The test host runs the real pipeline and records every published event in `host.Messages`. A handler on its own can be tested with a `FakeDispatcher`:

<<< @/../tests/DocSamples.Tests/EventsTests.cs#test-handler-unit{csharp}

## Planned, not yet available

::: warning Planned, not yet available
Nothing in this section exists in the code. It is the intended design, fenced as `text`.
:::

**Integration events** (`IIntegrationEvent`) go through the outbox to other services. Both kinds would use `IEventHandler<TEvent>` and `dispatcher.PublishAsync`, so moving an event from one kind to the other would not change handler code:

```text
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(
    [property: OrderingKey] Guid OrderId,
    Guid CustomerId,
    IReadOnlyList<OrderLine> Lines,
    decimal Total) : IIntegrationEvent;
```

| | Local event (`IEvent`), built | Integration event (`IIntegrationEvent`), planned |
|---|---|---|
| Reaches | Handlers in this process | Handlers in any service, including this one |
| `[Message]` name | Not needed | Required (SNW0102) |
| When handlers run | Inside `PublishAsync`, before it returns | After the publisher's transaction commits |
| A handler fails | The exception reaches the publisher | Only that handler retries; others are unaffected |
| Delivery | In-process call | At least once, effects deduplicated |

Each integration handler would be an independent consumer with its own subscription, dedupe record, transaction, retries and quarantine entry. If the email provider is down, the email handler retries on its own schedule and the shipment handler is not re-run. A handler in the publishing service would still run after commit, never inline.

**Custom publishers** would implement `IEventPublisher` and receive the handlers as `EventHandlerExecutor` values:

```text
public interface IEventPublisher
{
    ValueTask PublishAsync(IReadOnlyList<EventHandlerExecutor> handlers, IEvent evt, CancellationToken ct);
}
[PublishStrategy(Publisher = typeof(ContinueOnErrorPublisher))]
```

**Ordering attribute and local queues**: `[Order(n)]` on handler classes and `[LocalQueue]` are designed, not built. See [local queues](/guide/messaging/local-queues).

**Scheduling** (`dispatcher.ScheduleAsync`) and publish options (`PublishAsync(evt, o => o.OrderingKey = ...)`) belong to the messaging package.

**Test host additions** (`DeliverAsync`, `ExecuteAndWaitAsync`, `Scheduled<T>()`, `Quarantined()`) would arrive with the outbox.

## Related

- [Handlers](/guide/handlers/)
- [Sending and publishing](/guide/messaging/sending-and-publishing)
- [Local queues](/guide/messaging/local-queues)
- [Durability and the outbox](/guide/durability/)
- [Idempotency](/guide/durability/idempotency)
- [Sagas](/guide/sagas)
