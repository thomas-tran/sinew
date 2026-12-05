# Topics and broadcast

Topics let subscribers receive only the part of a message stream they care about: one region's prices, one category's stock changes. Broadcast sends a control message to every running instance of your own service. Both build on [static routing](/guide/messaging/routing): the route picks the transport, the topic narrows the audience within it.

In Sinew topics are **declared and reviewed**. Every topic template and every pattern a runtime topic may match appears in the manifest, so a new destination shows up in the pull request that creates it.

## Quick start

Catalog publishes every price change. The Australian storefront only wants Australian prices.

```csharp
// Contracts
[Message("pricing.price-changed", Version = 1)]
[Topic("pricing.{Region}.{Category}")]
public sealed record PriceChanged(string Sku, string Region, string Category, decimal Price) : IIntegrationEvent;
```

```csharp
// Catalog service: publish as usual; the topic is resolved from the message
await dispatcher.PublishAsync(new PriceChanged("SKU-1234", "au", "electronics", 1299m), ct);
// -> topic pricing.au.electronics
```

```csharp
// Australian storefront: only Australian prices, from any category
[Subscribe("pricing.au.*")]
public sealed class AuStorefrontPriceCache(IPriceCache cache) : IEventHandler<PriceChanged>
{
    public ValueTask HandleAsync(PriceChanged evt, CancellationToken ct) =>
        cache.SetAsync(evt.Sku, evt.Price, ct);
}
```

```csharp
// Program.cs in both services
o.Route("pricing.*").To("events");
```

The publisher does not know who subscribes. The subscriber does not know which broker carries the message. On RabbitMQ the subscription becomes a binding with routing key `pricing.au.*`; on Service Bus a subscription filter on the message subject; on Kafka a consumer-side filter.

## How it works

1. At build time the generator reads `[Topic]` templates and records them in the manifest, with the properties they read.
2. At publish time the template is filled from the message's properties. The resolved topic is stored on the outbox row, so a topic publish is exactly as durable as any other integration event.
3. The relay sends the message to the route's physical destination (for example the Kafka topic `pricing` or the RabbitMQ exchange `pricing`) with the resolved topic in the transport's native routing field.
4. Each subscriber's `[Subscribe]` patterns become broker-side filters where the transport supports them, and consumer-side filters where it does not.

## Topic templates

A template is a dot-separated string with `{Property}` placeholders. Each placeholder names a property on the message.

```csharp
[Topic("pricing.{Region}.{Category}")]
public sealed record PriceChanged(string Sku, string Region, string Category, decimal Price) : IIntegrationEvent;
```

Rules for resolved values:

| Rule | Behaviour |
|---|---|
| Case | Values are lowercased: `"AU"` becomes `au` |
| Allowed characters | Letters, digits and `-`. Spaces and `_` become `-` |
| Forbidden characters | `.`, `*`, `#`, `/`, `+` in a value fail the publish with `FailureKind.Invalid`, because they would change the topic's shape |
| Null or empty | Fails the publish with `FailureKind.Invalid` |
| Placeholder type | `string`, enums (by name), integers and `Guid`. Other types are a build error |

Templates are one per message type. The template's literal prefix (`pricing.` above) should match the message family, so routes and topics stay readable.

## Runtime topics

When the destination is known only at runtime, publish to a topic explicitly:

```csharp
// A flash sale announced to one region only
await dispatcher.PublishToTopicAsync("pricing.au.flash-sale", priceChanged, ct);

// Equivalent, through PublishOptions
await dispatcher.PublishAsync(priceChanged, o => o.Topic = "pricing.au.flash-sale", ct);
```

An explicit topic overrides the message's template for that publish. Runtime topics are only for `IIntegrationEvent` types.

## Governance

Runtime topics must match a declared pattern. Declare them once in configuration:

```csharp
o.Topics.Allow("pricing.{region}.*");          // {region}: exactly one segment, any value
```

| In an allow pattern | Matches |
|---|---|
| `literal` | That segment exactly |
| `{name}` | Exactly one segment, any value; the name documents what the segment means |
| `*` | Exactly one segment |
| `#` | Zero or more trailing segments |

The framework enforces this in three places:

1. **Build time.** Analyzer SNW0303 warns when a literal topic passed to `PublishToTopicAsync` or `PublishOptions.Topic` cannot match any declared pattern. The code fix adds the pattern to `o.Topics.Allow`.
2. **Dispatch time.** A runtime topic outside every declared pattern is rejected before it is staged: `PublishToTopicAsync` throws `DispatchException` with `FailureKind.Invalid` and a message naming the topic and the declared patterns. Nothing reaches the broker.
3. **Review time.** Templates and allow patterns are written to the manifest. `dotnet sinew diff --base <file>` shows added patterns in the pull request, next to access changes. See [manifest](/guide/security/manifest).

```text
warning SNW0303: Topic "pricing.nz.flash-sale" matches no declared topic pattern.
  Declared patterns in this host: (none for pricing.*)
  Fix: add o.Topics.Allow("pricing.{region}.*") or correct the topic.
```

Templates declared with `[Topic]` are allowed automatically; you only declare patterns for runtime topics.

::: tip
Keep allow patterns narrow. `pricing.#` lets any code create any pricing destination, which defeats the review. `pricing.{region}.*` documents exactly which shapes exist.
:::

## Subscribing

`[Subscribe]` on a handler limits which topics it receives. Without it, the handler receives every message of that type.

```csharp
[Subscribe("pricing.au.*")]                 // Australia, any category
public sealed class AuStorefrontPriceCache(IPriceCache cache) : IEventHandler<PriceChanged> { /* ... */ }

[Subscribe("pricing.*.electronics")]        // any region, electronics only
public sealed class ElectronicsIndexer(ISearchIndex index) : IEventHandler<PriceChanged> { /* ... */ }

[Subscribe("pricing.au.#"), Subscribe("pricing.nz.#")]   // several patterns: union
public sealed class OceaniaPriceAudit(AuditDb db) : IEventHandler<PriceChanged> { /* ... */ }
```

| Pattern element | Matches |
|---|---|
| `literal` | That segment |
| `*` | Exactly one segment |
| `#` | Zero or more segments; only as the last element |

A message whose topic matches none of a handler's patterns is settled for that handler without running it. On transports that filter on the broker it never arrives; on Kafka it is read and skipped (see the table below). Each handler is still an independent consumer with its own dedupe record and retries.

## Per-transport mapping

Each adapter maps a resolved topic and a subscription pattern to its broker's native features.

| Transport | Topic maps to | Subscriber filter | Filter runs on |
|---|---|---|---|
| RabbitMQ | Routing key on a topic exchange per message family | Binding pattern; `*` and `#` map directly (`pricing.au.*`, `pricing.#`) | Broker |
| Azure Service Bus | One Service Bus topic per family; resolved topic in the `Subject` property | Correlation filter on `Subject` for exact topics; SQL filter (`sys.Label LIKE 'pricing.au.%'`) for wildcards | Broker, with a consumer-side recheck for `*` because `LIKE` `%` also spans dots |
| Kafka, Event Hubs | One Kafka topic per family, resolved topic in a header; or one Kafka topic per value when the set of values is small and declared | Consumer-side filter on the header | Consumer: every subscriber reads the whole family |
| MQTT | Topic path with `/` separators: `pricing/au/electronics` | `+` for `*`, `#` for `#` | Broker |
| Dapr | Topic name per family, resolved topic in the CloudEvents `subject` | Dapr routing rules on `event.subject` | Dapr sidecar |
| Amazon SNS + SQS | One SNS topic per family; resolved topic and each placeholder value as message attributes | SNS subscription filter policy: `prefix` matching for trailing wildcards, equality on placeholder attributes for inner wildcards | Broker |
| Google Pub/Sub | One Pub/Sub topic per family; resolved topic and each placeholder value as message attributes | Subscription filter: `hasPrefix(attributes.topic, "pricing.au.")`, or equality on placeholder attributes | Broker |

Notes on the attribute-based brokers (SNS and Pub/Sub):

- The framework writes the resolved topic as an attribute named `topic`, and each placeholder value as `topic_<placeholder>` (for `PriceChanged`: `topic_region`, `topic_category`).
- `pricing.au.*` becomes a prefix filter: SNS `{"topic": [{"prefix": "pricing.au."}]}`, Pub/Sub `hasPrefix(attributes.topic, "pricing.au.")`.
- `pricing.*.electronics` cannot be expressed as a prefix, so it becomes an equality filter on the placeholder attribute: SNS `{"topic_category": ["electronics"]}`, Pub/Sub `attributes.topic_category = "electronics"`.
- Pub/Sub subscription filters cannot be changed after the subscription is created. Changing a `[Subscribe]` pattern on Pub/Sub means a new subscription, which the topology export handles as a replace.
- Native SQS/SNS and Pub/Sub adapters are planned after the Service Bus, Kafka and RabbitMQ adapters; until then, those brokers are reached through the [Dapr transport](/guide/transports/dapr). See [Amazon SQS and SNS](/guide/transports/amazon-sqs-sns) and [Google Pub/Sub](/guide/transports/google-pubsub).

### Kafka: header filtering or a topic per value

On Kafka and Event Hubs the broker cannot filter, so by default every subscriber reads the whole `pricing` topic and drops what it does not want. This costs network and CPU in proportion to what is dropped: a storefront that wants one region out of ten reads ten times what it handles.

When the set of values is small and known (five regions, not ten thousand SKUs), you can map each value to its own Kafka topic instead. Subscribers then read only the topics their patterns match. Which default to use on Kafka is still open and will be decided from measurements; the trade-off is subscriber read amplification against topic count. See [Kafka](/guide/transports/kafka).

## Broadcast to all instances

`BroadcastToInstancesAsync` sends a message to every running instance of **this** service. Use it for control messages: evicting a cache, reloading a feature flag, dropping a connection pool.

```csharp
[Message("catalog.invalidate-price-cache", Version = 1)]
public sealed record InvalidatePriceCache(string Sku) : IEvent;

[Transactional]
public sealed record UpdatePrice(string Sku, decimal Price) : ICommand;

public sealed class UpdatePriceHandler(CatalogDb db, IDispatcher dispatcher) : ICommandHandler<UpdatePrice>
{
    public async ValueTask HandleAsync(UpdatePrice cmd, CancellationToken ct)
    {
        var product = await db.Products.SingleAsync(p => p.Sku == cmd.Sku, ct);
        product.Price = cmd.Price;

        // Sent after commit, so no instance evicts before the new price is readable
        await dispatcher.BroadcastToInstancesAsync(new InvalidatePriceCache(cmd.Sku), ct);
    }
}

// Runs on every Catalog instance
public sealed class EvictPrice(IMemoryCache cache) : IEventHandler<InvalidatePriceCache>
{
    public ValueTask HandleAsync(InvalidatePriceCache evt, CancellationToken ct)
    {
        cache.Remove($"price:{evt.Sku}");
        return ValueTask.CompletedTask;
    }
}
```

### How broadcast is delivered

Each instance creates a non-durable subscription of its own when it starts:

| Transport | Per-instance subscription |
|---|---|
| Azure Service Bus | Auto-delete subscription on the service's broadcast topic |
| RabbitMQ | Exclusive, auto-delete queue bound to a fanout exchange |
| Kafka | A unique consumer group per instance, starting at the latest offset |
| MQTT | A clean-session subscription per instance |
| Dapr | Depends on the component; checked at startup |

Inside a unit of work the broadcast is staged and sent after commit, like any message. The send is therefore reliable; the **delivery** to each instance is not.

### At-most-once semantics

Broadcast delivery is **at most once** per instance:

- An instance that is starting, restarting or disconnected when the message is sent never sees it. Its subscription did not exist, or was deleted.
- There are no retries and no quarantine. A handler that throws logs the error and the message is dropped for that instance.
- There is no ordering guarantee between two broadcasts.

So every state a broadcast changes must also recover without it. For caches, always set a TTL as a backstop:

```csharp
cache.Set($"price:{sku}", price, TimeSpan.FromMinutes(5));   // stale for at most 5 minutes if a broadcast is missed
```

If every instance must apply a change reliably, store the change and have instances read it (a version number in the database, or a durable integration event consumed per instance with a stable instance identity). Broadcast is for speeding up convergence, not for correctness.

### Every broadcast type needs a handler

A broadcast message type with no handler in the service is a build error (SNW0003), even though ordinary events may have none. A broadcast nobody handles is always a mistake: either the handler was deleted, or the message is broadcast from the wrong service. Broadcast message types also need a stable `[Message]` name (SNW0102), because they cross process boundaries.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Template property null or invalid | Publish fails with `FailureKind.Invalid`; nothing staged |
| Runtime topic not declared | Publish fails with `FailureKind.Invalid`; nothing staged; SNW0303 at build time for literals |
| Topic handler fails | Normal error policy for that handler: retry, then quarantine |
| No subscriber matches a topic | The message is accepted by the broker and dropped by it (RabbitMQ, Service Bus, SNS, Pub/Sub) or skipped by consumers (Kafka). This is normal for topics |
| Broadcast missed by an instance | Not detected; rely on TTLs |
| Broadcast handler throws | Logged with a metric; not retried |

## Limits

- **One template per message type.** Use a runtime topic for exceptions.
- **Topic depth and length** are transport-dependent (for example MQTT topic levels, Service Bus subject length). Keep topics to a few short segments.
- **Kafka and Event Hubs cannot filter on the broker.** Subscribers read the whole family unless you use a topic per value.
- **Topic-per-tenant** is avoided except on MQTT, because topic counts explode. Put the tenant in the envelope instead (see [multi-tenancy](/guide/multi-tenancy)).
- **Broadcast reaches only this service's instances,** not other services. Use an integration event for those.
- **Kafka broadcast** creates one consumer group per instance. Groups of stopped instances are removed by the broker's offset retention, not immediately.

## Testing

The in-memory transport implements topic matching with the same rules as the adapters, so a feature test proves your patterns:

```csharp
[Fact]
public async Task Au_storefront_only_receives_australian_prices()
{
    await using var host = await TestHost.StartAsync(s => s.AddStorefrontModule());

    await host.ExecuteAndWaitAsync(async () =>
    {
        await host.DeliverAsync(new PriceChanged("SKU-1", "au", "electronics", 10m));
        await host.DeliverAsync(new PriceChanged("SKU-2", "nz", "electronics", 12m));
    });

    priceCache.Get("SKU-1").Should().Be(10m);
    priceCache.Get("SKU-2").Should().BeNull();
}
```

For governance, assert that an undeclared runtime topic is rejected:

```csharp
var act = () => host.SendAsync(new AnnounceFlashSale("nz"), caller: TestCaller.System("test"));
await act.Should().ThrowAsync<DispatchException>().Where(e => e.Failure == FailureKind.Invalid);
```

Broadcast handlers are ordinary event handlers; in the test host `BroadcastToInstancesAsync` delivers once to the single host instance.

## Related

- [Routing](/guide/messaging/routing)
- [Manifest and CI gate](/guide/security/manifest)
- [Transports and capabilities](/guide/transports/)
- [RabbitMQ](/guide/transports/rabbitmq)
- [Azure Service Bus](/guide/transports/azure-service-bus)
- [Kafka](/guide/transports/kafka)
