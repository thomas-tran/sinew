---
layout: home
title: "Sinew: a MediatR alternative and event-driven messaging library for .NET"
description: A .NET 10 or later library for dispatching commands, queries and events with access control on every route, and a transactional outbox for event-driven messaging.
type: concept
area: introduction
verified: 5457b84

hero:
  image:
    src: /sinew-mark.png
    alt: Sinew logo
  name: Sinew
  text: Commands, queries and events for .NET services, with access control on every route
  tagline: Events that survive a crash, and a reviewable record of who can call what. Handlers are wired at build time, with no assembly scanning.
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
  - title: Locked unless you open it
    details: Every message states who may send it. Users, services, workloads, jobs, AI agents and devices are separate kinds of caller. A message nobody opened cannot be reached from outside your process.
  - title: Access changes show up in review
    details: Sinew writes every route and its access rule to a file. CI compares it with the committed copy, so a change that lets more callers in is flagged in the pull request.
  - title: Events that survive a crash
    details: Events are saved in the same database transaction as your data, then sent. A crash between the two loses nothing, and duplicates are caught on the receiving side.
  - title: Mistakes fail the build
    details: A command or query with no handler, or with two, is a compile error. Wiring is generated code, so there is no scanning at startup. Native AOT was published and run on .NET 10 and .NET 11 for seven packages ([list](/introduction/target-frameworks#native-aot-and-trimming)).
  - title: Pipelines generated per message
    details: Each message type gets its own generated route, so a message pays only for the steps it uses. The one recorded benchmark, with the machine named, is in the stage status page.
  - title: Tests in a few lines
    details: Run a handler as any kind of caller, with no server. A conformance kit holds your own stores and transports to the same tests as the built-in ones.
---

<div class="home-section">
<div class="stats">
  <div class="stat"><strong>Build time</strong><span>handler wiring, no assembly scanning</span></div>
  <div class="stat"><strong>.NET 10 or later</strong><span>tested on .NET 10 and .NET 11</span></div>
  <div class="stat"><strong>Apache-2.0</strong><span>no licence keys, no paid tier</span></div>
</div>
</div>

<div class="home-section">

## Three questions every team eventually asks

<div class="problems">
<div class="problem">

### "Who is allowed to call this?"

In most services the answer is spread across controllers, filters and memory. With Sinew each message declares its callers and policy, the rule is enforced wherever the message arrives from, and the full list lives in one file that CI checks. `Agent` is one of the caller kinds, for AI assistants; your own code sets it, because no built-in adapter does.

</div>
<div class="problem">

### "Did that event actually go out?"

Saving an order and then publishing `OrderPlaced` is two steps, and a crash between them loses the event. Sinew saves the event in the same transaction as the order and sends it afterwards. The receiver records what it has handled, so a resend runs the handler once.

</div>
<div class="problem">

### "Why did this only break in production?"

Wiring found by reflection at startup fails late. Sinew's source generator writes the wiring when you build, so a command or query with no handler, or with two, is a compile error, startup does no scanning, and seven packages were published and run with Native AOT (see [Native AOT and trimming](/introduction/target-frameworks#native-aot-and-trimming)).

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

<<< @/../samples/DocSamples/GettingStarted.cs#command{csharp} [1. Message and handler]

<<< @/../samples/DocSamples/GettingStarted.cs#wiring{csharp} [2. Register and call]

<<< @/../tests/DocSamples.Tests/GettingStartedTests.cs#test-invalid{csharp} [3. Test it]

:::

</div>

<div class="home-section">

## What Sinew adds

Each of these exists in Sinew's code today. The [feature parity notes](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/feature-parity.md) compare Sinew with other libraries from their public documentation.

<div class="adv">
<div class="adv-card"><h3>Access rule on every route</h3><p>Caller kinds, plus checks such as "does this customer own this order", enforced wherever the call comes from.</p></div>
<div class="adv-card"><h3>Route manifest checked in CI</h3><p>Nobody widens access to a sensitive operation without it showing up in the pull request.</p></div>
<div class="adv-card"><h3>Fenced outbox relay</h3><p>If a relay pauses and another takes over, the old one can no longer mark messages as sent.</p></div>
<div class="adv-card"><h3>Content check on received messages</h3><p>A reused message ID with different content is rejected, not silently dropped as a duplicate.</p></div>
<div class="adv-card"><h3>Conformance test kits</h3><p>A store or transport you write for your own database or broker can be held to the same tests as the built-in ones.</p></div>
<div class="adv-card"><h3>Failures as values</h3><p>Validation errors and access denials come back as normal results that map straight to HTTP problem responses.</p></div>
</div>

</div>

<div class="home-section">

## For technical leaders

<div class="problems">
<div class="problem">

### Adoption

Apache-2.0. The runtime packages depend on Microsoft packages, plus Npgsql for the PostgreSQL store and `RabbitMQ.Client` for the RabbitMQ transport; the conformance kit depends on xUnit. You can adopt it one service at a time. It has no production history yet: read [choosing Sinew](/introduction/choosing) before you commit.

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

The latest published version is 1.0.0-rc.3, a release candidate on NuGet as a pre-release. 1.0.0 is not released. The public API surface is recorded in the `PublicAPI.Shipped.txt` files, and package validation compares each build with 1.0.0-rc.3. The [status page](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md) has the full list.

| Area | Status |
|---|---|
| Commands, queries, events, streams, behaviors, hooks, handler lifetimes, generic handlers | Built and tested |
| Access control, validation, route manifest and CLI, quarantine endpoints and CLI, MediatR compatibility package | Built and tested |
| ASP.NET Core endpoints, idempotent POST | Built and tested |
| Outbox, relay, consumer host, inbox, sagas, scheduling, batching, ordered consumption, encryption, quarantine, retention | Built and tested against in-memory, PostgreSQL and SQL Server |
| Stores: PostgreSQL, EF Core (SQL Server and PostgreSQL) | Built and tested |
| Transports: in-memory, Azure Service Bus, Azure Storage Queues, RabbitMQ, Azure Functions trigger adapter | Built; tested against fakes, Azurite, the Service Bus emulator and a RabbitMQ container, not against a real Azure service |
| Aspire shop sample | Built and run locally |
| Kafka, AWS and Google Cloud adapters, Cosmos DB and DynamoDB stores, Aspire package, AI package | Not built |

</div>

<div class="home-section">

## Learning path

| Step | Read | Why |
|---|---|---|
| 1. New to Sinew | [What is Sinew?](/introduction/what-is-sinew), [key capabilities](/introduction/capabilities) | Decide whether it fits |
| 2. Concepts | [Concept map](/concepts/) | The ideas in dependency order |
| 3. Tutorial | [Six-part track](/tutorials/) | Build the shop, one layer at a time |
| 4. Use case | [Use cases](/use-cases/) | See one problem solved, with the alternatives |
| 5. Guide | [How-to guides](/guide/) | Do one task |
| 6. Operations | [Operations](/operations/) | Run it and fix it |

The [learning path page](/introduction/learning-path) has shortcuts for MediatR users and operators.

</div>

<div class="home-section cta">

## Try it in ten minutes

The getting-started guide takes you from an empty project to a tested handler.

<a class="cta-button" href="./introduction/getting-started">Get started</a>

</div>
