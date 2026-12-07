---
layout: home

hero:
  image:
    src: /sinew-mark.png
    alt: Sinew logo
  name: Sinew
  text: Build event-driven .NET services that are secure by default
  tagline: Commands, queries and events with access control on every route, events that survive a crash, and a reviewable record of who can call what. Wired at build time. No reflection, no licence keys.
  actions:
    - theme: brand
      text: Get started
      link: /introduction/getting-started
    - theme: alt
      text: Why Sinew
      link: /introduction/what-is-sinew
    - theme: alt
      text: View on GitHub
      link: https://github.com/thomas-tran/sinew

features:
  - icon: 🔒
    title: Locked unless you open it
    details: Every message states who may send it, and users, services and AI agents are separate kinds of caller. A message nobody opened cannot be reached from outside your process.
  - icon: 🧾
    title: Access changes show up in review
    details: Sinew writes every route and its access rule to a file. CI compares it with the committed copy, so a change that lets more callers in is flagged in the pull request.
  - icon: 📬
    title: Events that survive a crash
    details: Events are saved in the same database transaction as your data, then sent. A crash between the two loses nothing, and duplicates are caught on the receiving side.
  - icon: ⚙️
    title: Mistakes fail the build
    details: A message with no handler, or with two, is a compile error. Wiring is generated code, so there is no scanning at startup. Native AOT is verified on .NET 10 for the core and the listed adapters.
  - icon: ⚡
    title: No allocations per call
    details: A warmed dispatch allocates zero bytes. Pipelines are generated per message type, so you pay only for the steps a message uses.
  - icon: 🧪
    title: Tests in a few lines
    details: Run a handler as any kind of caller, with a fake clock, and no server. Test kits let you prove that your own stores and transports behave like the built-in ones.
---

<div class="home-section">
<div class="stats">
  <div class="stat"><strong>0 bytes</strong><span>allocated per warmed dispatch</span></div>
  <div class="stat"><strong>Build time</strong><span>handler wiring, no reflection</span></div>
  <div class="stat"><strong>1,700+</strong><span>automated tests on .NET 10 and 11</span></div>
  <div class="stat"><strong>Apache-2.0</strong><span>no licence keys, no paid tier</span></div>
</div>
</div>

<div class="home-section">

## Three questions every team eventually asks

<div class="problems">
<div class="problem">

### "Who is allowed to call this?"

In most services the answer is spread across controllers, filters and memory. With Sinew each message declares its callers and policy, the rule is enforced wherever the message arrives from, and the full list lives in one file that CI checks. That includes AI agents, a kind of caller most frameworks do not model.

</div>
<div class="problem">

### "Did that event actually go out?"

Saving an order and then publishing `OrderPlaced` is two steps, and a crash between them loses the event. Sinew saves the event in the same transaction as the order and sends it afterwards. The receiver records what it has handled, so a resend runs the handler once.

</div>
<div class="problem">

### "Why did this only break in production?"

Wiring found by reflection at startup fails late. Sinew's source generator writes the wiring when you build, so a missing or duplicate handler is a compile error, startup does no scanning, and the verified packages publish with Native AOT on .NET 10 (see [Native AOT and trimming](/introduction/target-frameworks#native-aot-and-trimming)).

</div>
</div>

</div>

<div class="home-section">

## How it works

<img class="arch" src="/diagrams/sinew-architecture.svg" alt="Sinew architecture: at build time a source generator turns messages and handlers into routes and a route manifest; at run time callers reach a generated dispatch pipeline; handlers save data and events in one transaction and a fenced relay delivers them to a consumer with an inbox.">

1. **At build time**, a source generator reads your messages and handlers and writes the routes, the DI registration and a manifest of who can call what. CI compares the manifest with the committed copy.
2. **At run time**, every call goes through the same generated pipeline, whether it comes from an HTTP request, your own code or a queue. Access is checked before validation, and the handler runs last.
3. **For messaging**, the handler saves its data and the outgoing event in one transaction. A relay sends the event, and the receiving side's inbox makes sure it is handled once.

</div>

<div class="home-section">

## See it in code

::: code-group

```csharp [1. Message and handler]
[Access(Policy = "Orders.Place", Callers = CallerKinds.User | CallerKinds.Agent)]
public sealed record PlaceOrder(string Sku, int Quantity) : ICommand<OrderReceipt>;

public sealed class PlaceOrderHandler(Catalogue catalogue) : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) => /* ... */;
}
```

```csharp [2. Call it]
services.AddSinew().AddShopModule();   // AddShopModule() is generated from your handlers

var receipt = await dispatcher.SendAsync(new PlaceOrder("SKU-1", 2), ct);

// Or get expected failures as values instead of exceptions
var result = await dispatcher.TrySendAsync(new PlaceOrder("SKU-1", 2), ct);
```

```csharp [3. Publish safely]
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity) : IIntegrationEvent;

// Inside the handler, after writing the order in a PostgreSQL transaction:
using var joined = transactions.Use(store.Join(connection, transaction));
await dispatcher.PublishAsync(new OrderPlaced(orderId, command.Sku, command.Quantity), ct);
await transaction.CommitAsync(ct);   // the order and the event are saved together, or not at all
```

```csharp [4. Test it]
await using var host = await TestHost.StartAsync(s => s.AddShopModule());

var result = await host.TrySendAsync(new PlaceOrder("SKU-1", 2), TestCaller.Service("nightly-job"));

Assert.Equal(FailureKind.Denied, result.Problem?.Kind);   // services may not place orders
```

:::

</div>

<div class="home-section">

## Advantages you get only with Sinew

We compared Sinew with the documentation of the most used .NET dispatch and messaging libraries ([comparison](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/feature-parity.md)). None of them documents these, and each one exists in Sinew's code today.

<div class="adv">
<div class="adv-card"><span>🛡️</span><h3>Access rule on every route</h3><p>Caller kinds for users, services and AI agents, plus checks such as "does this customer own this order", enforced wherever the call comes from.</p></div>
<div class="adv-card"><span>🧾</span><h3>Route manifest checked in CI</h3><p>Nobody widens access to a sensitive operation without it showing up in the pull request.</p></div>
<div class="adv-card"><span>🔐</span><h3>Fenced outbox relay</h3><p>If a relay pauses and another takes over, the old one can no longer mark messages as sent.</p></div>
<div class="adv-card"><span>🔎</span><h3>Content check on received messages</h3><p>A reused message ID with different content is rejected, not silently dropped as a duplicate.</p></div>
<div class="adv-card"><span>🧪</span><h3>Conformance test kits</h3><p>Stores and transports you write for your own database or broker are held to the same tests as the built-in ones.</p></div>
<div class="adv-card"><span>✅</span><h3>Failures as values</h3><p>Validation errors and access denials come back as normal results that map straight to HTTP problem responses.</p></div>
</div>

</div>

<div class="home-section">

## For technical leaders

<div class="problems">
<div class="problem">

### Low adoption risk

Apache-2.0 with no commercial dependencies. Runtime dependencies are Microsoft packages, plus Npgsql for PostgreSQL. Adopt it one service at a time; nothing requires a platform rewrite.

</div>
<div class="problem">

### Decisions you can audit

Architecture decision records explain each design choice and the options rejected. A public status page lists what is built, what is not, and where the code differs from the design.

</div>
<div class="problem">

### One framework, small to large

Start with in-process commands and queries. Add the outbox and sagas when a service needs messaging. The same handlers keep working as you grow.

</div>
</div>

</div>

<div class="home-section">

## Where it stands

Sinew is in preview and not yet published to NuGet; you reference it from source today. Version 1.0 is planned to add Azure Service Bus, an EF Core store, batching, ordered processing per key, message encryption and an end-to-end sample on .NET Aspire. The [status page](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md) has the full list and is updated with every change.

| Area | Status |
|---|---|
| Commands, queries, events, streams, behaviors, hooks, handler lifetimes, generic handlers | Built and tested |
| Access control, validation, route manifest and CLI | Built and tested |
| ASP.NET Core endpoints | Built, with documented gaps |
| Outbox with `PublishAsync`, relay, inbox, sagas, PostgreSQL store | Built and tested; you start the relay yourself for now |
| Azure Service Bus, EF Core, batching, ordering per key, encryption, Aspire sample | Planned for 1.0 |

</div>

<div class="home-section cta">

## Try it in ten minutes

The getting-started guide takes you from an empty project to a tested handler.

<a class="cta-button" href="./introduction/getting-started">Get started</a>

</div>
