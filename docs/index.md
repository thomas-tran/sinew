---
layout: home

hero:
  image:
    src: /sinew-mark.png
    alt: Sinew logo
  name: Sinew
  text: Typed dispatch for .NET, with the controls your reviewers ask for
  tagline: Replace MediatR with handlers that are compiled, access-checked and easy to test. Add a transactional outbox and sagas when you need messaging. No reflection on the hot path, Native AOT ready.
  actions:
    - theme: brand
      text: Get started
      link: /introduction/getting-started
    - theme: alt
      text: Why Sinew
      link: /introduction/what-is-sinew
    - theme: alt
      text: Coming from MediatR
      link: /introduction/from-mediatr

features:
  - icon: 📄
    title: Two files per feature
    details: A message and a handler. SendAsync, PublishAsync and pipeline behaviors work the way MediatR users expect, so a new teammate reads the first feature and understands the rest.
  - icon: ⚙️
    title: Compiled, not reflected
    details: A Roslyn source generator wires handlers and pipelines at build time. No assembly scanning and no runtime code generation, so startup is predictable and trimming and Native AOT work.
  - icon: 🔒
    title: Access that fails closed
    details: A message is internal until you expose it. Callers are users, services or AI agents, and a route nobody authorised cannot be reached from outside the process.
  - icon: 🧾
    title: A manifest your CI reviews
    details: Every route, who may call it and which policy guards it is written to a file. The sinew tool compares it with the committed copy, so widening access shows up in the pull request.
  - icon: 📬
    title: Messaging when you need it
    details: Transactional outbox, inbox deduplication, a fenced relay and lightweight sagas, tested on PostgreSQL. Add them to one service without rewriting the others.
  - icon: 🧭
    title: Move off MediatR in steps
    details: A compatibility package runs existing pipeline behaviors on Sinew while you migrate handler by handler. The migration guide lists what works and what does not.
---

<div class="home-section">

## Two files, one call

```csharp
public sealed record PlaceOrder(string Sku, int Quantity) : ICommand<OrderReceipt>;

public sealed class PlaceOrderHandler(Catalogue catalogue) : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) => /* ... */;
}

services.AddSinew().AddShopModule();   // generated from the handlers in your project

var receipt = await dispatcher.SendAsync(new PlaceOrder("SKU-1", 2), ct);
```

The generator finds the handler, builds the pipeline for `PlaceOrder` and reports a build error if a message has no handler or two.

</div>

<div class="home-section">

## Why teams choose it

| If you are | You get |
|---|---|
| **A CTO or engineering manager** | A written, reviewable record of who can call what, an Apache-2.0 library with no commercial dependencies, and one framework that grows from an in-process dispatcher to durable messaging. |
| **A solution architect** | Clear delivery guarantees, an explicit failure model, and design documents that say where the code differs from the design. |
| **A developer** | Familiar `Send` and `Publish`, build-time errors instead of runtime surprises, and a test kit that runs a handler with a fake caller in a few lines. |
| **Using an AI coding assistant** | An instruction file and an `llms.txt` index so the assistant uses the current API. See [Using Sinew with AI coding assistants](/guide/ai-assistants). |

</div>

<div class="home-section">

## Where it stands

Sinew is in preview. The table is the short version; [Stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md) is the full list and is updated with every change.

| Area | Status |
|---|---|
| Commands, queries, events, stream queries, behaviors, hooks | Built and tested |
| Access control, validation, route manifest and CLI | Built and tested |
| ASP.NET Core endpoints, MediatR compatibility package | Built, with documented gaps |
| Outbox, inbox, relay, sagas, PostgreSQL store, in-memory transport | Built as libraries; not yet connected to `PublishAsync` |
| Azure Service Bus, EF Core store, batching, partitioned ordering, message encryption | Planned for 1.0 |
| AWS and Google Cloud adapters | Planned after the Azure stack |

</div>
