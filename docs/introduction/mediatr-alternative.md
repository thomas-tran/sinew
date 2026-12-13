---
title: "MediatR alternatives for .NET"
description: The options when MediatR 13 and later needs a licence key, compared by licence, how handlers are found, Native AOT and messaging, with the cases where Sinew is not the right choice.
type: concept
area: introduction
verified: 1380fd6
---

# MediatR alternatives for .NET

::: info Status
Built. Tested on .NET 10 and .NET 11 (see [what is Sinew](/introduction/what-is-sinew) for the built list). Verified against: in-process fakes, containers and emulators. Not verified: any production use of Sinew, any real Azure service. The MediatR licence terms below were read on its authors' [announcement](https://www.jimmybogard.com/automapper-and-mediatr-commercial-editions-launch-today/) and [licensing FAQ](https://luckypennysoftware.com/faq) on 13 December 2026. The licence and feature notes on Mediator and Wolverine come from their repository READMEs read on the same day. Other statements about competitors come from the repository's [feature parity](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/feature-parity.md) research and were not re-checked. Licence terms change, so read the current terms before you decide.
:::

MediatR is the mediator library most .NET teams know. Teams look for an alternative for one of three reasons: the licence of version 13 and later, the start-up assembly scan and runtime reflection, or the wish to send events to other services without writing the outbox themselves. This page lists the realistic options, says what each one costs you, and says when to stay where you are.

## Definition

A mediator library routes a message object, such as `PlaceOrder`, to the handler that owns it, so callers do not reference handlers directly. A MediatR alternative is any library that keeps that model: requests, handlers, notifications and pipeline behaviors. See the [glossary](/reference/glossary) for the terms used on this site.

## Context

Version 13.0.0 of MediatR changed its licence. The packages are now dual-licensed: the Reciprocal Public License 1.5 (RPL-1.5), or a commercial licence from Lucky Penny Software. Versions before 13.0.0 stay under the licence they were released with. That change is what sends most teams looking.

## Concepts

### Option 1: stay on MediatR 12.x

Versions before 13.0.0 remain under their original open-source licence indefinitely, according to the licensing FAQ. The same FAQ says Lucky Penny provides no support, security updates, warranty or indemnity for them. Staying is free and needs no change, and a security fix in the library would have to come from a fork or from you.

### Option 2: use MediatR 13 or later

You have two ways to use it.

- **RPL-1.5.** The source is licensed under it at no cost. It is a reciprocal licence, so read its terms with your legal team before you ship a product that includes it.
- **Commercial licence.** A free Community tier exists for organisations that meet every criterion in the FAQ: gross annual revenue under US$5 million, no more than US$10 million of outside capital, not a government body, and not a university using it for institutional software. The key is issued for 12 months, and you confirm eligibility each year. No licence is needed for development, CI/CD, staging, QA or other non-production environments. Above the Community limits the licence is paid.

### Option 3: another source-generated mediator

The [Mediator](https://github.com/martinothamar/Mediator) library by Martin Othamar is MIT-licensed. Its README describes a source-generator implementation with full Native AOT support. It covers in-process dispatch. It does not ship messaging between services, so an outbox or broker integration is a separate decision.

### Option 4: Wolverine

[Wolverine](https://github.com/JasperFx/wolverine) is MIT-licensed. Its README calls it a mediator and message bus, so it covers both in-process dispatch and messaging. Its handler conventions differ from MediatR's interfaces, so moving to it means rewriting handlers, not swapping a package. Check its documentation for the transports and stores it supports today.

### Option 5: Sinew

Sinew is Apache-2.0 with no licence key and no revenue threshold. It keeps MediatR's programming model (`SendAsync`, `PublishAsync`, handlers, behaviors) and changes how the pieces are wired and guarded:

- Handlers are found at build time by a source generator. A missing or duplicate handler is a build error, and there is no assembly scan.
- Every route can declare who may call it with `[Access]`, and a route without it is not reachable from outside the process.
- A transactional outbox, an inbox, sagas and scheduling are in the library, with PostgreSQL, SQL Server (through Entity Framework Core) and in-memory stores, and RabbitMQ, Azure Service Bus and Azure Storage Queues transports.
- [`Sinew.Compat.MediatR`](/introduction/from-mediatr) lets existing MediatR 12.x code compile on Sinew first, so you migrate one project at a time.

The cost is maturity. Sinew's latest version is a release candidate (1.0.0-rc.2), it has no production history, and it supports `net10.0` and `net11.0` only. See [Choosing Sinew](/introduction/choosing) for the full list of cases where another tool is the better choice.

## Compare and choose

Read the rows as "if this is your main need, start here". Evaluate more than one option before you commit.

| If your main need is | Start with |
|---|---|
| No change now, and you accept running a version without vendor security updates | Option 1, MediatR 12.x |
| The same library, with a vendor behind it | Option 2, MediatR 13 or later, on the licence that fits your organisation |
| Fast in-process dispatch, an MIT licence and Native AOT, nothing more | Option 3, a source-generated mediator |
| Dispatch and messaging from one framework with years of production use | Option 4, Wolverine |
| Build-time wiring, caller-based access control and an outbox, with a path off MediatR that migrates one project at a time | Option 5, Sinew |
| A commercially supported product with an SLA today | A vendor-supported framework such as NServiceBus; Sinew ships no support contract |

How the code differs between MediatR and Sinew is on [MediatR vs Sinew](/introduction/mediatr-vs-sinew).

## Limits and non-goals

- This page does not rank the options. A fair ranking needs your constraints: licence appetite, target framework, brokers, Native AOT and how much you can own.
- Licence terms and eligibility limits belong to their owners. This page records what their pages said on 13 December 2026.
- Sinew is not a stream processor, an event store, a workflow engine or an actor runtime, and it does not provide exactly-once delivery. It has no Kafka, Amazon or Google Cloud adapter.

## Related

- [MediatR vs Sinew](/introduction/mediatr-vs-sinew)
- [Migrating from MediatR](/introduction/from-mediatr)
- [Choosing Sinew](/introduction/choosing)
- [Migrating from Wolverine, MassTransit or NServiceBus](/introduction/from-wolverine)
