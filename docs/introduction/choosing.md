---
title: "Choosing Sinew"
description: When Sinew fits a service or platform, when another tool is the better choice, and the main risk of adopting a framework with no production history.
type: concept
area: introduction
verified: af13b92
---

# Choosing Sinew

::: info Status
Built. Tested on .NET 10 and .NET 11 (see [what is Sinew](/introduction/what-is-sinew) for the built list). Verified against: in-process fakes, containers and emulators. Not verified: any production use, any real Azure service. Competitor statements below come from each project's public pages as read by the repository's [feature parity](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/feature-parity.md) research on 6 December 2026 and were not re-checked for this page. Licence terms change, so recheck them before a purchasing decision.
:::

This page helps you decide whether Sinew fits, and says plainly when it does not.

::: warning The main risk
Sinew has no production history, and its latest version is a release candidate (1.0.0-rc.3); 1.0.0 is not released. The alternatives named here have been used in production for years, according to their own pages. If you need something in production this quarter, or a vendor support contract, choose an existing tool.
:::

## Definition

Choosing a framework means weighing what it offers today against what you need, its maturity, and who will own it.

## Context

Sinew combines in-process dispatch with a MediatR-like API, an access policy on every route, and a messaging core (outbox, inbox, sagas, scheduling) over pluggable stores and transports. It is a library you build into your services, owned by your team.

## Concepts

### Choose Sinew when most of these are true

- You are replacing MediatR across several services and want compile-time wiring and no assembly scanning.
- You want to review, in pull requests, which commands are reachable from which caller kinds (`dotnet sinew manifest`).
- You need the outbox, an inbox, sagas and scheduling over PostgreSQL, SQL Server or Azure messaging, with one pipeline for local and remote events.
- Native AOT or allocation rate matters for the packages whose AOT run is listed on [target frameworks](/introduction/target-frameworks).
- A team can own the framework, including defects.

### Choose something else when

The right-hand column names tools to evaluate. Check each project's current documentation and licence terms before you decide.

| If you need | Tools to evaluate |
|---|---|
| A commercially supported product with an SLA today | NServiceBus or MassTransit (commercial editions) |
| Kafka, Amazon SQS/SNS or Google Pub/Sub adapters now | Wolverine, MassTransit or NServiceBus; Sinew has no such adapter |
| Event sourcing on PostgreSQL | Wolverine with Marten |
| Long-running, human-in-the-loop workflows | Temporal or Durable Task; Sinew sagas cover short compensating flows |
| Millions of stateful entities with in-memory state | Orleans |
| Services in many languages sharing one messaging layer | Dapr |
| Only fast in-process dispatch | A source-generated mediator library |
| Windowed joins over streams | Flink or Kafka Streams |

## How it works

Read the "Choose something else when" table first. If a row matches a need you cannot drop, evaluate the tool it names. If none match and the Sinew list fits, run a pilot with `Sinew.Testing` and the [Aspire shop sample](/guide/samples/aspire-shop) before committing.

## Using it

Evidence to ask a pilot for:

- A migration of one real service using [from MediatR](/introduction/from-mediatr), [from Mediator.Net](/introduction/from-mediator-net), [from MassTransit](/introduction/from-masstransit) or [from Wolverine, MassTransit or NServiceBus](/introduction/from-wolverine).
- A run of your own failure cases against the [failure behaviour](/guide/operations/failure-behaviour) matrix.
- Your own measurement. The only recorded numbers are in the [performance section of stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md#performance), from one named machine.

## Configuration

None.

## Behaviour under failure

If the pilot fails, the exit is the transport and store boundary: the governed dispatcher stays, and the messaging core can be replaced by another framework behind it. This path has not been built or tested.

## Security considerations

One outside security review of Sinew was done in December 2026. It was not a dedicated cryptography review. See the [threat model](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/threat-model.md) and [SECURITY.md](https://github.com/thomas-tran/sinew/blob/develop/SECURITY.md).

## Limits and non-goals

Sinew is not a stream processor, an event store, a workflow engine or an actor runtime. It does not provide exactly-once delivery. It supports `net10.0` and `net11.0` only (contracts also on `netstandard2.0`). It ships no support contract.

## Operations

You own upgrades, on-call for framework defects and the store schema: see [support and versions](/guide/support).

## Compare and choose

Feature-by-feature comparison with MediatR, Wolverine, MassTransit, NServiceBus and others, with a status per Sinew feature and the gaps, is in [feature parity](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/feature-parity.md). Where Sinew is behind today: transport and store breadth, event sourcing, years of production use, commercial support.

Checklist before you decide:

- [ ] List the services in scope and how many use MediatR today.
- [ ] Decide whether the route manifest and access policy are a requirement.
- [ ] List the brokers and stores you run now; check each against the built adapters.
- [ ] Confirm you do not need event sourcing, long-running workflows or polyglot messaging from the same tool.
- [ ] Confirm a team can own the framework.

## Related

- [What is Sinew?](/introduction/what-is-sinew)
- [MediatR alternatives for .NET](/introduction/mediatr-alternative)
- [MediatR vs Sinew](/introduction/mediatr-vs-sinew)
- [Migrating from MediatR](/introduction/from-mediatr)
- [Migrating from Wolverine, MassTransit or NServiceBus](/introduction/from-wolverine)
- [Supported .NET versions](/introduction/target-frameworks)
- [Transports](/guide/transports/)
