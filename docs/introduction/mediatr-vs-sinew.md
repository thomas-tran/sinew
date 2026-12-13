---
title: "MediatR vs Sinew"
description: "Side-by-side code and behaviour for MediatR and Sinew: the same handlers compiled on both, what changes, what Sinew adds, what MediatR has that Sinew does not, and the recorded dispatch cost."
type: concept
area: introduction
verified: 1380fd6
---

# MediatR vs Sinew

::: info Status
Built. Tested on .NET 10 and .NET 11: `Sinew.Compat.MediatR` and the native interfaces, with the complete program in `samples/Migration.FromMediatR` and the native shop in `samples/DocSamples`. Verified against: MediatR 12.5.0 source compatibility of that sample's `Shop.cs`, built both ways with the same output. Not verified: any production use of Sinew, MediatR 13 and later behaviour (the licence terms were read on 13 December 2026; the API was not re-checked). Not built: `Send(object)`, MediatR streaming and pre- and post-processors in the compatibility package, custom notification publishers.
:::

This page puts MediatR and Sinew side by side. It shows the same handlers compiling on both, lists what changes when you move, and says plainly what MediatR has that Sinew does not. If you are choosing between several libraries, start with [MediatR alternatives for .NET](/introduction/mediatr-alternative).

## Definition

MediatR and Sinew both route a message to a handler through a pipeline of behaviors. They differ in how handlers are found, who may call a route, and what happens to events that leave the process. See the [glossary](/reference/glossary) for the terms.

## Context

Sinew keeps MediatR's programming model on purpose. The calls and the handler shapes look the same, so the comparison is about wiring, guarantees and scope, not about learning a new style.

## The same code, on both

This is MediatR 12.5.0 code. It compiles against the `MediatR` package and against `Sinew.Compat.MediatR`, unchanged.

<<< @/../samples/Migration.FromMediatR/Shop.cs#request-handler{csharp}

<<< @/../samples/Migration.FromMediatR/Shop.cs#notification{csharp}

<<< @/../samples/Migration.FromMediatR/Shop.cs#behavior{csharp}

The sample differs between the two versions by eight lines of `Program.cs` and one line of the project file. [Migrating from MediatR](/introduction/from-mediatr) shows them and the steps.

## The same shop, in native Sinew

When you move a route to Sinew's own interfaces, the request says its kind (`ICommand<T>` or `IQuery<T>`), the handler returns a `ValueTask`, and the route can state who may call it.

<<< @/../samples/DocSamples/GettingStarted.cs#query{csharp}

<<< @/../samples/DocSamples/GettingStarted.cs#command{csharp}

<<< @/../samples/DocSamples/GettingStarted.cs#event-handler{csharp}

## What differs

| Area | MediatR | Sinew |
|---|---|---|
| Licence | 12.x under its original open-source licence; 13.0.0 and later under RPL-1.5 or a commercial licence, with a free Community tier under stated limits ([terms](/introduction/mediatr-alternative#option-2-use-mediatr-13-or-later)) | Apache-2.0, no licence key, no revenue threshold |
| How handlers are found | An assembly scan at start-up (`AddMediatR` with `RegisterServicesFromAssembly`) | A source generator writes the routes at build time; a missing handler is build error `SNW0001`, a duplicate is `SNW0002` |
| Who may call a route | Not part of the library | `[Access]` on the message states the allowed callers; a route without it is not reachable from outside the process; a scope with no caller is refused (`no-caller-context`) |
| Behaviors | `IPipelineBehavior<,>` | The same shape through `Sinew.Compat.MediatR`; native routes use Sinew behaviors, validators and hooks. Behaviors run after access and validation |
| Events to other services | Not part of the library | Transactional outbox, relay, consumer host and inbox, over PostgreSQL, Entity Framework Core (SQL Server and PostgreSQL) and in-memory stores and RabbitMQ, Azure Service Bus, Azure Storage Queues and in-memory transports |
| Long-running coordination | Not part of the library | Sagas with compensation, and scheduling |
| Testing | Your own fakes | `Sinew.Testing`: run any handler as any kind of caller without a server |
| Native AOT | Not claimed here | Verified for a listed set of Sinew packages on .NET 10 and .NET 11, not for the compatibility package or the EF Core store ([target frameworks](/introduction/target-frameworks)) |
| Handler lifetime | Transient by default | Scoped by default; `[HandlerLifetime]` changes it |
| Target frameworks | Check its package page | `net10.0` and `net11.0` (contracts also on `netstandard2.0`) |

## What MediatR has that Sinew does not

- **Years of production use.** Sinew has none, and its latest version is a release candidate.
- **A vendor and a paid support route.** Sinew ships no support contract and no response-time guarantee.
- **Features the compatibility package does not provide.** These fail to compile instead of misbehaving: `Send(object)` and `Publish(object)`, `IStreamRequest<T>` (use a native stream query), `IRequestPreProcessor<>` and `IRequestPostProcessor<,>` (use a behavior or native hooks), `IRequestExceptionHandler<,,>`, and custom `INotificationPublisher` implementations. The full table is in [Migrating from MediatR](/introduction/from-mediatr#what-does-not-compile).
- **A wide set of community posts, samples and answers.** Sinew's documentation is the main source.

## Recorded dispatch cost

The repository records one benchmark, measured with BenchmarkDotNet on .NET 10.0.15 and an Intel Core i7-10700K, for a query that returns its argument in one DI scope:

| Case | Mean | Allocated per call |
|---|---|---|
| Sinew, no behaviors | 73.1 ns | none |
| Sinew, two behaviors | 143.1 ns | none |
| MediatR 12.5.0, two behaviors | 154.8 ns | 584 B |

The baseline moves between runs on this machine, so the difference between rows is the figure to read. These are one machine and one case. Measure your own handlers before you rely on them. The method and the other rows are in the [performance section of stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md#performance).

## Security considerations

Migrated MediatR requests have no `[Access]`, so they are internal: reachable through `IDispatcher` in the same process and nothing else. To expose one over HTTP or a broker, move it to a native route and declare the allowed callers. See the [access guide](/guide/security/access).

## Limits and non-goals

- This page covers the programming model and the guarantees around it, not every MediatR option. Statements about MediatR come from its public documentation and licensing pages and may change with new versions.
- Sinew does not provide exactly-once delivery, and has no Kafka, Amazon or Google Cloud adapter.

## Compare and choose

Move to Sinew when build-time wiring, caller-based access control or an outbox are requirements, and a team can own a release-candidate framework. Stay on MediatR when you need a vendor behind the library today, or when only in-process dispatch matters and your licence position is settled. [MediatR alternatives for .NET](/introduction/mediatr-alternative) lists the other options.

## Related

- [MediatR alternatives for .NET](/introduction/mediatr-alternative)
- [Migrating from MediatR](/introduction/from-mediatr)
- [Use case: Migrating from MediatR](/use-cases/migrating-from-mediatr)
- [Choosing Sinew](/introduction/choosing)
- [Getting started](/introduction/getting-started)
