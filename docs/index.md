---
layout: home

hero:
  image:
    src: /sinew-mark.png
    alt: Sinew logo
  name: Sinew
  text: Build secure, event-driven .NET apps with less code
  tagline: Sinew connects your commands, queries and events to handlers, checks who is allowed to call each one, and keeps events safe when something crashes. Wiring is generated at build time, so it is fast and ready for Native AOT.
  actions:
    - theme: brand
      text: Get started
      link: /introduction/getting-started
    - theme: alt
      text: Why Sinew
      link: /introduction/what-is-sinew
    - theme: alt
      text: Compare with others
      link: /introduction/choosing

features:
  - icon: 📄
    title: Two files per feature
    details: A message and a handler. A new teammate reads the first feature and understands the rest.
  - icon: 🔒
    title: Locked unless you open it
    details: A message can only be sent from inside your process until you say who else may send it. Users, services and AI agents are separate caller types.
  - icon: 🧾
    title: A list of who can call what
    details: Sinew writes every route and its access rule to a file. Your build compares it with the saved copy, so a pull request that widens access is flagged.
  - icon: ⚙️
    title: Mistakes show up at build time
    details: A message with no handler, or with two, is a build error, not a crash in production. Wiring is generated code, so there is no scanning at startup.
  - icon: 📬
    title: Events that survive a crash
    details: Events are saved in the same database transaction as your change, then sent. Duplicates are caught on the receiving side. Tested on PostgreSQL.
  - icon: 🧪
    title: Tests without a server
    details: Run a handler with a fake caller and a fake clock in a few lines. Test kits for your own stores and transports are included.
---

<div class="home-section">

## What it looks like

```csharp
public sealed record PlaceOrder(string Sku, int Quantity) : ICommand<OrderReceipt>;

public sealed class PlaceOrderHandler(Catalogue catalogue) : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) => /* ... */;
}

services.AddSinew().AddShopModule();   // generated from the handlers in your project

var receipt = await dispatcher.SendAsync(new PlaceOrder("SKU-1", 2), ct);
```

Sinew finds the handler and builds the call path for `PlaceOrder`. If a message has no handler, or two, the build fails and says which.

</div>

<div class="home-section">

## What other libraries do not give you

These are things the documentation of the libraries we compared against ([Wolverine, Mediator.Net, DispatchR and others](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/feature-parity.md)) does not show. We checked that each one exists in Sinew's code.

| Feature | Why it matters |
|---|---|
| **An access rule on every route**, with separate caller types for users, services and AI agents, and a check for "does this user own this order" | Access is enforced where the message is handled, whether it arrives over HTTP, from a queue or from code. |
| **A route manifest that your build checks** | A change that lets more callers reach a route cannot slip through review unnoticed. |
| **Fencing on the outbox relay** | If a relay is paused and another takes over, the old one cannot mark messages as sent. |
| **Payload check on the receiving side** | If a message ID is reused with different content, it is rejected instead of silently dropped as a duplicate. |
| **No memory allocated on the dispatch path**, measured | Less garbage collection under load. We measured this on one machine; the numbers are in the status page. |
| **Test kits for your own stores and transports** | If you write an adapter for another database or broker, you can prove it behaves like the built-in ones. |
| **Expected failures as values** (`TrySendAsync`) next to exceptions (`SendAsync`) | Validation errors and access denials become normal results, and map to HTTP problem responses. |

</div>

<div class="home-section">

## Who it is for

| If you are | What you get |
|---|---|
| **A CTO or engineering manager** | A written record of who can call what, an Apache-2.0 library with no commercial dependencies, and one framework that grows from in-process calls to durable messaging. |
| **A solution architect** | Clear delivery guarantees, a written failure model, and design documents that say where the code differs from the design. |
| **A developer** | Plain `Send` and `Publish`, build errors instead of runtime surprises, and a test kit that fits in a few lines. |
| **Using an AI coding assistant** | An instruction file and an `llms.txt` index so the assistant uses the current API. See [Using Sinew with AI coding assistants](/guide/ai-assistants). |

</div>

<div class="home-section">

## Where it stands

Sinew is in preview. This table is the short version. [Stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md) is the full list, updated with every change.

| Area | Status |
|---|---|
| Commands, queries, events, stream queries, behaviors, hooks | Built and tested |
| Access control, validation, route manifest and CLI | Built and tested |
| ASP.NET Core endpoints | Built, with documented gaps |
| Saving events with `PublishAsync`, relay, inbox, sagas, PostgreSQL store | Built and tested; nothing starts the relay for you yet |
| Azure Service Bus, EF Core store, batching, ordered processing per key, message encryption | Planned for 1.0 |
| AWS and Google Cloud adapters | Planned after the Azure stack |

</div>
