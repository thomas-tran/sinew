# Messages

A message is a C# record that describes either a request (do this, tell me that) or a fact (this happened). Every use case in Sinew starts with one. This page explains the five message kinds and how to choose between them, how to name and version messages that cross a process boundary, the compatibility rules the build enforces, serialization, and how to share contracts with other services.

## Quick start

```csharp
// A query: read data, return a result, no side effects
public sealed record GetProduct(string Sku) : IQuery<ProductDto>;

// A command: change state in this service
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;

// An integration event: tell other services something happened
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(
    [property: OrderingKey] Guid OrderId,
    Guid CustomerId,
    IReadOnlyList<OrderLine> Lines,
    decimal Total) : IIntegrationEvent;
```

That is all a message needs. There is no registration: the source generator finds the record, finds its handler, and records the message in the manifest.

## The five kinds

| Kind | Interface | Result | Handlers | Crosses the process? |
|---|---|---|---|---|
| Command | `ICommand` or `ICommand<TResult>` | None, or one value | Exactly one | Only as a remote command (with `[Message]`) |
| Query | `IQuery<TResult>` | One value | Exactly one | No |
| Event | `IEvent` | None | Zero or more | No |
| Integration event | `IIntegrationEvent` | None | Zero or more, in any service | Yes, through the outbox |
| Stream query | `IStreamQuery<TItem>` | A sequence of items | Exactly one | No |

All five derive from `IMessage`, which is what scheduling and other generic APIs accept.

### Commands

A command asks this service to change something. It has exactly one handler; a second handler is build error SNW0002.

```csharp
public sealed record AddToCart(Guid CartId, string Sku, int Quantity) : ICommand;

[Access(Policy = "Orders.Place")]
[Transactional, Idempotent]
public sealed record PlaceOrder(Guid CartId, Address ShipTo) : ICommand<OrderReceipt>;
```

Return only what the caller needs to continue (an ID, a receipt). Do not return the whole aggregate.

### Remote commands

A command with a stable `[Message]` name and **no handler in this service** is a remote command. `SendAsync` stages it in the outbox, and the one service that owns it handles it later:

```csharp
// In the shared Payments contracts package
[Message("payments.authorize-payment", Version = 1)]
public sealed record AuthorizePayment(Guid OrderId, decimal Amount) : ICommand;

// In the checkout saga (Orders service): no local handler, so this goes to Service Bus
Send(new AuthorizePayment(e.OrderId, State.Total));
```

A remote command has no return value. If the sender needs an answer, the owner publishes an event (`PaymentAuthorized`), and a saga or handler reacts to it.

### Queries

A query reads data and must not change state. Queries are never routed to a transport.

```csharp
public sealed record GetCart(Guid CartId) : IQuery<CartDto>;

[Access(Policy = "Orders.ReadOwn", Callers = CallerKinds.User | CallerKinds.Agent)]
public sealed record GetOrderStatus(Guid OrderId) : IQuery<OrderStatusDto>;
```

### Events

An `IEvent` tells other parts of **this** service that something happened. It never leaves the process, has any number of handlers (including none) and needs no `[Message]` name.

```csharp
public sealed record CartAbandoned(Guid CartId, Guid CustomerId) : IEvent;
```

### Integration events

An `IIntegrationEvent` tells **other services** that something happened. It goes through the outbox, so it commits with your business data and is delivered at least once, with effects deduplicated. It must have a `[Message]` name (SNW0102).

```csharp
[Message("inventory.stock-reserved", Version = 1)]
public sealed record StockReserved(Guid OrderId) : IIntegrationEvent;

[Message("storefront.product-viewed", Version = 1), Delivery(DeliveryMode.BestEffort)]
public sealed record ProductViewed(string Sku, Guid? UserId, DateTimeOffset At) : IIntegrationEvent;
```

`[Delivery(DeliveryMode.BestEffort)]` skips the outbox for high-volume, loss-tolerant signals such as clickstream. The default is `Durable`.

### Stream queries

An `IStreamQuery<TItem>` returns items as they become available, as an `IAsyncEnumerable<TItem>`. Use it for AI token streams, large exports and live feeds. See [streaming](/guide/handlers/streaming).

```csharp
public sealed record AskShoppingAssistant(string Question) : IStreamQuery<string>;
```

### Choosing

| You want to | Use | Example |
|---|---|---|
| Read data | `IQuery<T>` | `GetProduct`, `GetCart` |
| Change state here | `ICommand` / `ICommand<T>` | `AddToCart`, `PlaceOrder` |
| Let other parts of this service react | `IEvent` | `CartAbandoned` |
| Tell other services something happened | `IIntegrationEvent` + `[Message]` | `OrderPlaced` |
| Ask one other service to do one thing | `ICommand` + `[Message]`, no local handler | `AuthorizePayment` |
| Return items over time | `IStreamQuery<T>` | `AskShoppingAssistant` |

Two common mistakes:

- **Integration events for request and reply.** If you publish `GetStockLevel` and wait for `StockLevelReturned`, you have built a slow, fragile RPC. Call the other service over HTTP or gRPC, or keep a local read model fed by its events.
- **Commands for facts.** `NotifyShippingThatOrderWasConfirmed` couples Orders to Shipping. Publish `OrderConfirmed` and let Shipping decide.

## Message names

`[Message]` gives a message a stable wire identity that does not depend on its CLR type name or namespace. You can rename or move the C# record freely; the name on the wire stays the same.

```csharp
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(...) : IIntegrationEvent;
```

### When a name is required

| Message | `[Message]` |
|---|---|
| `IIntegrationEvent` | Required (SNW0102) |
| Remote command | Required (SNW0102) |
| Command or event handled by a durable local queue | Optional; the generator derives one from the namespace if missing |
| Local command, query, `IEvent`, stream query | Not used |

### Naming rules

1. **Lowercase, dot-separated, kebab-case words:** `<context>.<name>`, for example `orders.order-placed`, `payments.authorize-payment`, `inventory.stock-changed`.
2. **The first segment names the message family**, usually the owning bounded context (`orders`, `payments`) or a family it publishes (`pricing`, from Catalog). Routes match on it (`"orders.*": "events"`), so keep it short and stable.
3. **Events are past tense** (`order-placed`), **commands are imperative** (`authorize-payment`).
4. **Never reuse a name** for a different meaning, even after deleting the old message. Consumers and dead-letter stores may still hold the old one.
5. **Never put the version in the name.** `orders.order-placed-v2` is a different message to every router and subscriber. Use `Version`.

The SNW0102 code fix inserts a name derived from the namespace: `Shop.Orders.Contracts.OrderPlaced` becomes `orders.order-placed`. Review it before committing; once released, it cannot change.

### Wire identity and the allowlist

The CLR type name never appears on the wire. The envelope carries the message name and version (in the CloudEvents `type` and `dataschema` attributes), and the receiving service resolves the CLR type from its manifest. A name and version that the receiver does not know is rejected **before deserialization** and quarantined with reason `UnknownContract`. This closes the class of attacks that rely on type names in payloads. See [envelope and codecs](/design/envelope-and-codecs).

## Versioning

`Version` is an integer that starts at 1. You change it only for a breaking change. Most changes are not breaking.

### Compatible changes (keep the version)

| Change | Why it is safe |
|---|---|
| Add an optional property (nullable, or with a default) | Old readers ignore it; new readers get the default from old messages |
| Rename the C# property but keep the wire name with `[JsonPropertyName]` | The JSON is unchanged |
| Rename or move the record type | The CLR name is not on the wire |
| Reorder properties (JSON) | JSON is keyed by name |
| Widen an access level | Not a schema change (but see [manifest](/guide/security/manifest)) |

```csharp
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(
    [property: OrderingKey] Guid OrderId,
    Guid CustomerId,
    IReadOnlyList<OrderLine> Lines,
    decimal Total,
    string? Currency = null)          // added later: optional, still Version = 1
    : IIntegrationEvent;
```

### Breaking changes (new version)

| Change | What breaks |
|---|---|
| Remove a required property | Readers that need it fail or get a default and behave wrongly |
| Add a required property | Old messages cannot satisfy it |
| Change a property's type (`decimal Total` to `Money Total`) | Old payloads fail to deserialize |
| Rename a property's wire name | Readers see the old field disappear |
| Change the `[OrderingKey]` property | Ordered consumers would interleave keys |
| Add an enum member | Old readers reject the unknown value |
| Change Protobuf field numbers | Fields are read into the wrong slots |

Removing an optional property deserializes on both sides, so it does not need a new version, but the manifest diff marks it for review: a reader that relies on it silently gets the default.

Changing the `[Message]` name is not a new version: it is a new message.

### Shipping a new version

Keep the old record, give the new one the next version, and add an upcaster that converts old messages to the new shape. Consumers then handle only the latest type.

```csharp
namespace Shop.Orders.Contracts.Legacy
{
    [Message("orders.order-placed", Version = 1)]
    public sealed record OrderPlacedV1(Guid OrderId, Guid CustomerId, IReadOnlyList<OrderLine> Lines, decimal Total)
        : IIntegrationEvent;
}

namespace Shop.Orders.Contracts
{
    [Message("orders.order-placed", Version = 2)]
    public sealed record OrderPlaced(
        [property: OrderingKey] Guid OrderId,
        Guid CustomerId,
        IReadOnlyList<OrderLine> Lines,
        Money Total) : IIntegrationEvent;

    public sealed class OrderPlacedV1ToV2 : IUpcaster<OrderPlacedV1, OrderPlaced>
    {
        public OrderPlaced Upcast(OrderPlacedV1 old) =>
            new(old.OrderId, old.CustomerId, old.Lines, new Money(old.Total, "AUD"));
    }
}
```

Upcaster rules:

- **Pure and synchronous.** No I/O and no injected services. An upcaster runs inside deserialization, before the pipeline, and may run many times for the same message during redelivery.
- **One step at a time.** Write v1 to v2 and v2 to v3; the generator chains them.
- **Discovered at build time.** No registration. A source type that has an upcaster does not need its own handler, so SNW0001 does not fire for `OrderPlacedV1`.

Rollout order matters, because a reader that does not know v2 quarantines it as `UnknownContract`:

1. Ship the contracts package with both versions and the upcaster.
2. **Deploy every consumer** (Inventory, the checkout saga, Shipping). They now read v1 and v2.
3. **Deploy the producer** (Orders). It now emits v2.
4. Remove `OrderPlacedV1` only after the longest replay and quarantine retention has passed.

If you deploy a producer first by mistake, messages are quarantined, not lost. Deploy the readers, then replay the quarantined messages (see [quarantine](/guide/durability/quarantine)).

### The schema gate (SNW0104)

The generator records a schema for every named message in the manifest. Analyzer SNW0104 compares each schema with the last released manifest and fails the build when a change is breaking but the version did not change.

```text
error SNW0104: Message 'orders.order-placed' version 1 changed incompatibly since the
last release: property 'Total' changed type from 'decimal' to 'Money'.
Keep version 1 compatible, or add version 2 with an upcaster from version 1.
```

The baseline is the manifest your release pipeline publishes. Point the build at it with an MSBuild property:

```xml
<PropertyGroup>
  <SinewManifestBaseline>$(MSBuildThisFileDirectory)manifest/released.json</SinewManifestBaseline>
</PropertyGroup>
```

CI runs the same comparison across services with `dotnet sinew diff --base manifest/released.json`, which exits non-zero on a breaking change or an access widening. There is no override attribute: a breaking change that really is intended (for example, the message was never consumed) needs reviewer approval on the manifest diff. See [manifest and CI gate](/guide/security/manifest) and [versioning design](/design/versioning-and-compatibility).

## Designing message records

- **Use `sealed record`** with positional or `init` properties. Messages are immutable once dispatched.
- **Carry identifiers, not entities.** `OrderPlaced` carries `OrderId` and the lines the consumer needs, not the EF Core `Order` entity.
- **Make each event self-contained enough** that common consumers do not need to call back. Inventory needs the lines; Loyalty needs the total.
- **Use `DateTimeOffset`, `decimal` for money (with a currency when you have more than one), `Guid` for IDs** and `IReadOnlyList<T>` for collections.
- **Never put card numbers or secrets in a message.** Use payment tokens. Mark personal data with `[PersonalData]`, and add `[Encrypted]` on transport routes (SNW0601). See [encryption](/guide/security/encryption).
- **One `[OrderingKey]` at most** (SNW0301). See [partitioning](/guide/messaging/partitioning).

## Serialization

### Default: System.Text.Json source generation

The generator emits a `JsonSerializerContext` covering every message type the service sends or receives, including types from referenced contracts packages. You do not write or register it. Nothing uses reflection-based serialization, so Native AOT and trimming work.

Standard System.Text.Json attributes apply:

```csharp
[Message("pricing.price-changed", Version = 1)]
public sealed record PriceChanged(
    string Sku,
    string Region,
    string Category,
    [property: JsonPropertyName("price")] decimal Price) : IIntegrationEvent;
```

Defaults: camelCase property names, enums as strings, `null` properties omitted, unknown properties ignored (so adding a property stays compatible).

### Closed hierarchies

A message property can be a closed hierarchy, for example a payment method that is a card token or a wallet:

```csharp
public abstract record PaymentMethod;
public sealed record CardToken(string Token) : PaymentMethod;
public sealed record Wallet(string Provider, string WalletId) : PaymentMethod;
```

On .NET 11 the codec uses System.Text.Json's support for C# 15 union types and closed hierarchies. On .NET 10 the generator emits the equivalent `[JsonDerivedType]` configuration in the generated context. Either way you do not maintain the derived-type list by hand, and adding a new case is a breaking change for SNW0104 (old readers reject the new discriminator). See [target frameworks](/introduction/target-frameworks).

### Deserialization limits

Before deserializing, the consumer checks size and depth: the payload must fit the transport's message limit (or be a claim-check reference), and nesting depth must not exceed `Serialization:MaxDepth` (default 64). Payloads that fail either check are quarantined without being parsed.

### Other codecs

Add a codec package and select it per route. Hot routes at T2 and above often use Protobuf to cut payload size and CPU.

| Codec | Package | Content type | Notes |
|---|---|---|---|
| JSON (default) | built in | `application/json` | Source-generated; readable in quarantine tools |
| Protobuf | `Sinew.Codecs.Protobuf` | `application/protobuf` | Field numbers via `[ProtoMember]`; never reuse a number |
| MessagePack | `Sinew.Codecs.MessagePack` | `application/msgpack` | Compact, schema-less |
| Avro | `Sinew.Codecs.Avro` | `application/avro` | Schemas registered with a schema registry |

```csharp
builder.Services.AddSinew(o =>
{
    o.Codecs.AddProtobuf();
    o.Codecs.AddAvro(registry => registry.Url = new Uri("https://schema-registry.internal"));

    o.Route("pricing.*").To("events").Codec("protobuf");   // PriceChanged at peak volume
});
```

The codec is recorded in the envelope's `datacontenttype`, and consumers choose a decoder from that header. To switch a route's codec, deploy consumers that have the new codec package first, then change the producer's route.

## Contracts packages

Messages that cross service boundaries live in a contracts project that both sides reference. `Sinew.Abstractions` targets `net10.0`, `net11.0` and `netstandard2.0` and has no dependencies, so a contracts package can be consumed by older services that only exchange messages over a transport.

```xml
<!-- Shop.Orders.Contracts.csproj -->
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks>
    <LangVersion>latest</LangVersion>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Sinew.Abstractions" Version="1.*" />
  </ItemGroup>
</Project>
```

Rules for contracts projects:

- **Messages and the DTOs they carry only.** No handlers, no EF Core types, no services.
- **Records on `netstandard2.0`** need the `IsExternalInit` polyfill type (or a package that supplies it) for `init` and positional records.
- **Analyzers run in the services, not the contracts project.** The generator and analyzers ship in the `Sinew` package, which services reference. SNW0102 and SNW0104 fire when a service that publishes or consumes the message builds.
- **Version the package with the messages.** A new message version is a minor package release; removing an old version is a major one.
- **One contracts package per owning context** (`Shop.Orders.Contracts`, `Shop.Payments.Contracts`). Message names in a package usually share its first segment.

## Large messages

Payloads above the transport's limit go through claim check: the body is written to blob storage and the envelope carries a reference. Kafka's default limit is about 1 MB; Service Bus Standard is 256 KB. Claim check is on by default at T4 and configurable per route below that. Keep ordinary messages small: a product catalog import should send one message per product, or a reference to a file, not one 50 MB message. See [claim check](/guide/durability/claim-check).

## Failure behaviour

| Situation | Result |
|---|---|
| Unknown name or version at the consumer | Rejected before deserialization; quarantined as `UnknownContract` |
| Payload over the size or depth limit | Quarantined without parsing |
| Deserialization fails | Quarantined as `InvalidPayload`; not retried |
| Same message ID with different payload bytes | Quarantined as `IdConflict` |
| `[Expires]` passed before handling | Quarantined as `Expired` |

## Testing

```csharp
[Fact]
public void OrderPlaced_v1_upcasts_to_v2()
{
    var v1 = new OrderPlacedV1(orderId, customerId, lines, 120.50m);

    var v2 = new OrderPlacedV1ToV2().Upcast(v1);

    v2.Total.Should().Be(new Money(120.50m, "AUD"));
}

[Fact]
public async Task Inventory_accepts_version_1_messages()
{
    await using var host = await TestHost.StartAsync(s => s.AddInventoryModule());

    await host.DeliverAsync(new OrderPlacedV1(orderId, customerId, lines, 120.50m));

    host.Published<StockReserved>().Should().ContainSingle(e => e.OrderId == orderId);
}
```

## Related

- [Handlers](/guide/handlers/)
- [Sending and publishing](/guide/messaging/sending-and-publishing)
- [Routing](/guide/messaging/routing)
- [Manifest and CI gate](/guide/security/manifest)
- [Envelope and codecs design](/design/envelope-and-codecs)
- [Versioning and compatibility design](/design/versioning-and-compatibility)
