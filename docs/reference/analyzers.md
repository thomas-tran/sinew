# Analyzer reference

Sinew's analyzers ship in the `Sinew` package and run in the IDE and in every build, on both `net10.0` and `net11.0`. They are produced by the same generator that wires dispatch, so they see exactly what the generated code will do. This page lists every rule.

::: warning Status
Stage 1 ships three things from this page: SNW0001 and SNW0002 (reported by the generator), the SNW0001 code fix (generate a handler stub), and SNW0201 with its code fix. SNW0002 has no fix. The code uses the ID SNW0003 for a different rule (a type that implements a Sinew contract but cannot be used by generated code), so the broadcast rule below is planned. The generator also reports SNW0004 to SNW0009, SNW0011 and SNW0012, listed under [Generator diagnostics](#generator-diagnostics-built). SNW0101 and SNW0102 need `[Message]` and the HTTP, transport and MCP bindings, which do not exist yet. Every other rule is planned.
:::

## Summary

| ID | Severity | Rule | Code fix |
|---|---|---|---|
| [SNW0001](#snw0001) | Error | Message has no handler | Generate handler stub |
| [SNW0002](#snw0002) | Error | Command or query has more than one handler | — |
| [SNW0003](#snw0003) | Error | Broadcast message type has no handler | Generate handler stub |
| [SNW0101](#snw0101) | Error | Route is bound (HTTP, transport or MCP) but has no `[Access]` | Insert `[Access(Policy = "")]` |
| [SNW0102](#snw0102) | Error | Integration event or remote command has no stable `[Message]` name | Insert name derived from namespace |
| [SNW0103](#snw0103) | Warning | Access widened compared with the last manifest | — (CI enforces) |
| [SNW0104](#snw0104) | Error | Message schema change breaks compatibility with the last released version | — (CI enforces) |
| [SNW0201](#snw0201) | Warning | Blocking on async in a handler | Convert to `await` |
| [SNW0202](#snw0202) | Info | Integration event published outside a transactional route | Add `[Transactional]` |
| [SNW0203](#snw0203) | Warning | `HandlerIsIdempotent` declared on a handler that inserts rows | — |
| [SNW0204](#snw0204) | Warning | `HttpClient` call without an idempotency key on a durable route | Pass `IMessageContext.IdempotencyKey` |
| [SNW0301](#snw0301) | Error | More than one `[OrderingKey]` on a message | — |
| [SNW0302](#snw0302) | Error | Ordered route uses an error action that breaks per-key order (`Requeue`) | Replace with `ThenSchedule` |
| [SNW0303](#snw0303) | Warning | Literal runtime topic matches no declared topic pattern | Add the pattern to `o.Topics.Allow` |
| [SNW0401](#snw0401) | Error | Saga handler is `async` or performs I/O | Move the work to a command handler |
| [SNW0402](#snw0402) | Error | Message handled by a saga has no correlation property | — |
| [SNW0403](#snw0403) | Error | After-commit hook writes through the unit of work | Move the write to an after hook |
| [SNW0501](#snw0501) | Error | A module calls another module's internal route | Expose the route or publish an event |
| [SNW0601](#snw0601) | Warning | Message on a transport route carries personal data but is not `[Encrypted]` | Add `[Encrypted]` |

## Configuring severity

All rules except SNW0101 can be configured in `.editorconfig`:

```text
[*.cs]
dotnet_diagnostic.SNW0202.severity = warning     # make the info visible in the build output
dotnet_diagnostic.SNW0601.severity = error       # require encryption for personal data
```

SNW0101 is marked not configurable: a bound route without an access level never builds. Suppress any other rule for one location with `#pragma warning disable SNWnnnn` and a comment explaining why; suppressions are visible in code review. This does not work for the warnings the generator reports (SNW0006, SNW0008, SNW0009): they carry a file position, not a syntax tree, so use `dotnet_diagnostic.SNWnnnn.severity` or `NoWarn`.

## Handlers

### SNW0001

**Error. Message has no handler.** A command, query or stream query is declared in the compilation but no handler for it exists. Remote commands (a `[Message]` command routed to a transport) and integration events that this service only publishes are exempt.

```csharp
public sealed record GetCart(Guid CartId) : IQuery<CartDto>;
// SNW0001: 'GetCart' has no handler. Add a class implementing IQueryHandler<GetCart, CartDto>.
```

**Fix:** the code fix generates `GetCartHandler` with a `NotImplementedException` body in the message's namespace.

### SNW0002

**Error. Command or query has more than one handler.** Commands and queries have exactly one handler. Events may have many.

```csharp
public sealed class PlaceOrderHandler   : ICommandHandler<PlaceOrder, OrderReceipt> { /* ... */ }
public sealed class PlaceOrderHandlerV2 : ICommandHandler<PlaceOrder, OrderReceipt> { /* ... */ }
// SNW0002: 'PlaceOrder' has 2 handlers: PlaceOrderHandler, PlaceOrderHandlerV2.
```

**Fix:** delete one, or put the variation in a behavior or feature flag inside one handler.

### SNW0003

**Error. Broadcast message type has no handler.** A message sent with `BroadcastToInstancesAsync` reaches every running instance of the service through a non-durable subscription. An instance with no handler for it would drop the message silently, so every broadcast message type must have a handler in the service that broadcasts it.

```csharp
public sealed record InvalidatePriceCache(string Sku) : IEvent;
await dispatcher.BroadcastToInstancesAsync(new InvalidatePriceCache(sku), ct);
// SNW0003: 'InvalidatePriceCache' is broadcast to all instances but has no handler in this service.
```

**Fix:** the code fix generates an `IEventHandler<InvalidatePriceCache>` stub. See [topics and broadcast](/guide/messaging/topics-and-broadcast).

## Access and contracts

### SNW0101

**Error, not configurable. Route is bound but has no `[Access]`.** A message is bound with `MapCommand`, `MapQuery`, `MapStream` or `MapMcpTools`, or is a remote command consumed from a transport with an explicit binding, but its type has no access level. (Integration events consumed from a transport have an implicit `Workload` access level; see [access policy](/guide/security/access#default-internal-routes).)

```csharp
public sealed record CancelOrder(Guid OrderId) : ICommand;
app.MapCommand<CancelOrder>("/orders/{orderId}", method: "DELETE");
// SNW0101: 'CancelOrder' is bound to HTTP DELETE /orders/{orderId} but has no [Access]. Routes are internal until they declare who may call them.
```

**Fix:** the code fix inserts `[Access(Policy = "")]`; an empty policy is itself a build error, so you must name a real policy.

### SNW0102

**Error. No stable `[Message]` name.** An integration event, or a command routed to a transport, would otherwise be identified by its CLR type name, which changes when you rename or move the class.

```csharp
public sealed record OrderShipped(Guid OrderId, string Carrier) : IIntegrationEvent;
// SNW0102: Integration event 'OrderShipped' has no [Message] name.
```

**Fix:** the code fix inserts `[Message("shipping.order-shipped", Version = 1)]`, derived from the namespace and type name. Never change the name afterwards.

### SNW0103

**Warning. Access widened compared with the last manifest.** Compares the route with the committed `sinew.manifest.json` (an `AdditionalFiles` input): a new binding, a caller kind added, a policy changed or a resource authorizer removed.

```csharp
[Access(Policy = "Orders.ReadOwn", Callers = CallerKinds.User | CallerKinds.Agent)]   // was: User
public sealed record GetOrderStatus(Guid OrderId) : IQuery<OrderStatusDto>;
// SNW0103: Access to 'GetOrderStatus' widened: caller kind 'Agent' added. Regenerate the manifest; the change needs CODEOWNERS approval.
```

**Fix:** none in code. Regenerate and commit the manifest; the [CI gate](/guide/security/manifest) enforces approval.

### SNW0104

**Error. Breaking schema change.** A contract changed in a way its compatibility mode does not allow (removed or retyped property, new required property, renamed `[Message]`, changed ordering key) without a new version.

```csharp
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced([property: OrderingKey] Guid OrderId, Guid CustomerId, decimal Total) : IIntegrationEvent;
// SNW0104: 'orders.order-placed' v1 is not compatible with the released schema: property 'Lines' removed (compatibility: Full).
```

**Fix:** revert, or add a new record with `Version = 2` and publish both until consumers have moved. See [messages](/guide/messages).

## Async and durability

### SNW0201

**Warning. Blocking on async in a handler.** `.Result`, `.Wait()` or `.GetAwaiter().GetResult()` on a task inside a handler, behavior or hook.

```csharp
var cart = carts.GetAsync(cmd.CartId, ct).Result;
// SNW0201: Blocking on an async call in 'PlaceOrderHandler'. This can exhaust the thread pool under load.
```

**Fix:** the code fix converts the call to `await` and makes the method `async`.

### SNW0202

**Info. Integration event published outside a transactional route.** The event is still durable (it goes through the outbox), but it is not atomic with your business writes: the write can succeed and the event fail to stage, or the reverse.

```csharp
public sealed record AddToCart(Guid CartId, string Sku, int Quantity) : ICommand;
// handler: await dispatcher.PublishAsync(new CartUpdated(...), ct);
// SNW0202: 'CartUpdated' is published from non-transactional route 'AddToCart'; the event is durable but not atomic with the handler's writes.
```

**Fix:** the code fix adds `[Transactional]` to the command.

### SNW0203

**Warning. `HandlerIsIdempotent` on a handler that inserts rows.** `[Dedupe(DedupeStrategy.HandlerIsIdempotent)]` tells the framework not to write a dedupe record. A handler that inserts rows (EF Core `Add`, `INSERT` without a conflict clause) is usually not idempotent, so redelivery creates duplicates.

```csharp
[Dedupe(DedupeStrategy.HandlerIsIdempotent)]
public sealed class RecordShipment(ShippingDb db) : IEventHandler<OrderConfirmed>
{
    public ValueTask HandleAsync(OrderConfirmed evt, CancellationToken ct) { db.Shipments.Add(new Shipment(evt.OrderId)); return default; }
}
// SNW0203: 'RecordShipment' declares HandlerIsIdempotent but inserts into 'Shipments'. Use an upsert, or remove the attribute to use the inbox.
```

**Fix:** use an upsert or conditional write keyed on a business ID, or remove the attribute.

### SNW0204

**Warning. Outbound call without an idempotency key.** A handler on a durable route calls `HttpClient` without passing `IMessageContext.IdempotencyKey` (as an `Idempotency-Key` header or through a typed client parameter). If the handler is retried after the call succeeded, the downstream effect happens twice.

```csharp
await http.PostAsJsonAsync("/v1/authorizations", new { cmd.OrderId, cmd.Amount }, ct);
// SNW0204: 'AuthorizePaymentHandler' calls HttpClient on durable route 'payments.authorize-payment' without an idempotency key.
```

**Fix:** the code fix adds `request.Headers.Add("Idempotency-Key", message.IdempotencyKey)` and injects `IMessageContext`.

## Ordering and topics

### SNW0301

**Error. More than one `[OrderingKey]`.** A message has one ordering key. For a composite key, expose one property that combines the parts.

```csharp
public sealed record StockChanged([property: OrderingKey] string Sku, [property: OrderingKey] string Warehouse, int Available) : IIntegrationEvent;
// SNW0301: 'StockChanged' declares 2 ordering keys (Sku, Warehouse).
```

**Fix:** keep one, or add `[OrderingKey] public string StockKey => $"{Warehouse}:{Sku}";`.

### SNW0302

**Error. Order-breaking error action on an ordered route.** On a route with per-key ordering, `Requeue()` (or a custom action that abandons the message to the broker) puts the failing message behind later ones, so later messages for the same key overtake it.

```csharp
o.Route("orders.*").To("events").Ordered();
o.Errors.For<OrderPlaced>().On<TimeoutException>().Requeue();
// SNW0302: Error action 'Requeue' on ordered route 'orders.*' lets later messages for the same OrderId overtake the failing one.
```

**Fix:** the code fix replaces it with `ThenSchedule(...)`, which parks the key and retries through the store in order. See [partitioning](/guide/messaging/partitioning).

### SNW0303

**Warning. Literal topic matches no declared pattern.** A string literal passed to `PublishToTopicAsync` cannot match any pattern in `o.Topics.Allow`, so the publish will be rejected at runtime.

```csharp
await dispatcher.PublishToTopicAsync("prices.au.flash-sale", evt, ct);
// SNW0303: Topic 'prices.au.flash-sale' matches no declared pattern (declared: 'pricing.{region}.*').
```

**Fix:** correct the literal, or add the pattern with `o.Topics.Allow(...)` (a reviewed manifest change).

## Sagas and hooks

### SNW0401

**Error. Saga handler is `async` or performs I/O.** Saga handlers update state and emit messages; the framework saves both in one transaction. Awaiting or calling a database, `HttpClient` or file API inside one breaks that model.

```csharp
public async Task Handle(StockReserved e) => State.Total = await pricing.GetTotalAsync(e.OrderId);
// SNW0401: Saga handler 'CheckoutSaga.Handle(StockReserved)' is async. Saga handlers must be synchronous and perform no I/O.
```

**Fix:** move the I/O to a command handler and send that command from the saga.

### SNW0402

**Error. Saga message has no correlation property.** Every message a saga handles must carry the property named in `CorrelateBy`.

```csharp
[Saga(CorrelateBy = "OrderId", Timeout = "00:15:00")]
public sealed class CheckoutSaga : Saga<CheckoutState> { public void Handle(PaymentGatewayDown e) { /* ... */ } }
// SNW0402: 'PaymentGatewayDown' is handled by saga 'CheckoutSaga' but has no 'OrderId' property.
```

**Fix:** add the property, or handle the message outside the saga and send a correlated message.

### SNW0403

**Error. After-commit hook writes through the unit of work.** After-commit hooks run after the transaction committed, so a write through `IUnitOfWork` or the business `DbContext` there is either lost or committed outside any transaction.

```csharp
public sealed class RecordAudit(OrdersDb db) : IAfterCommit<PlaceOrder, OrderReceipt>
{
    public ValueTask AfterCommitAsync(PlaceOrder cmd, OrderReceipt r, CancellationToken ct) { db.Audit.Add(new(r.OrderId)); return default; }
}
// SNW0403: 'RecordAudit' writes through 'OrdersDb' in an after-commit hook; the transaction has already committed.
```

**Fix:** the code fix converts it to an `IAfterHandler<PlaceOrder, OrderReceipt>`, which runs before commit.

## Modules and data protection

### SNW0501

**Error. Cross-module internal call.** In a [modular monolith](/guide/hosting#modular-monolith), code in one module sends a route that is internal to another module.

```csharp
await dispatcher.SendAsync(new AdjustStockLevel(sku, -1), ct);   // from module Orders
// SNW0501: 'Shop.Inventory.AdjustStockLevel' is internal to module 'Inventory' and cannot be called from module 'Orders'.
```

**Fix:** expose the route with `[Access]`, or publish an event the other module handles.

### SNW0601

**Warning. Personal data without `[Encrypted]` on a transport route.** A message routed to a transport has a `[PersonalData]` property but is not encrypted.

```csharp
[Message("loyalty.points-awarded", Version = 1)]
public sealed record PointsAwarded(Guid CustomerId, [property: PersonalData] string Email, int Points) : IIntegrationEvent;
// SNW0601: 'PointsAwarded' is routed to a transport and carries personal data (Email) but is not [Encrypted].
```

**Fix:** the code fix adds `[Encrypted]`. Better still, remove the personal data and let consumers look it up. See [encryption](/guide/security/encryption).

## Related

- [Diagnostics](/guide/diagnostics)
- [Manifest and CI gate](/guide/security/manifest)
- [Source generator design](/design/source-generator)

## Generator diagnostics (built)

These are reported by the source generator today, with the IDs the code uses. They are not all the IDs the analyzer catalog above reserves: SNW0003 is used here for a different rule. See [handlers](/guide/handlers/) for the rules in context.

| ID | Severity | Rule |
|---|---|---|
| SNW0001 | Error | A command, query or stream query, including a closed generic message written in the project, has no handler |
| SNW0002 | Error | A command, query or stream query has more than one handler |
| SNW0003 | Error | A type that implements a Sinew contract is private or protected, nested in a generic type, or a generic validator, authorizer or hook |
| SNW0004 | Error | A handler is for an abstract or interface message type that is never dispatched |
| SNW0005 | Error | A singleton handler takes `IDispatcher`, `ICallerContext`, `ICallerContextAccessor`, a MediatR compatibility service, or a type this module registers as scoped |
| SNW0006 | Warning | `[HandlerLifetime]` on a class that implements no handler interface |
| SNW0007 | Error | A generic handler cannot be closed: bare type parameter as a command or query message, a type parameter the message does not determine, an `unmanaged` constraint, a type argument generated code cannot name, or a type parameter inside an array or tuple |
| SNW0008 | Warning | A generic handler is never registered because no closed message it can handle is written in the project |
| SNW0009 | Warning | A transient handler is disposable |
| SNW0011 | Error | `[Use]` or `[assembly: ApplyBehavior]` names a type that is not an open generic behavior with two type parameters |
| SNW0012 | Error | The behavior named by `[Use]` has constraints the message does not satisfy |

SNW0005, SNW0007 and SNW0008 have no code fix. The handlers guide explains [lifetime checks](/guide/handlers/#choosing-a-handler-lifetime) and [generic handlers](/guide/handlers/#generic-handlers).
