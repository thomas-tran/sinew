# Choosing Sinew

This page helps you decide whether Sinew fits your service or platform, and when another tool is the better choice. It is written to be honest about trade-offs, including the biggest one: Sinew is a proposed design and has no production history yet.

::: warning The main risk
Sinew does not exist yet. Every alternative on this page has years of production use. The delivery plan has gates (local core, policy, messaging core, transports, hyperscale, pilot) that decide whether building and owning it is worth the cost. If you need something in production this quarter, choose an existing tool and revisit later.
:::

## Short answer

Choose Sinew when **most** of these are true:

- You are replacing MediatR across many services and want to avoid per-team licences.
- You need to know, and review in pull requests, which commands are reachable from HTTP, brokers and AI agents.
- You run more than one broker (for example Service Bus and Kafka), or expect to move between them, and want the same guarantees on each.
- You need the outbox, duplicate handling, sagas and per-key ordering without each team building them.
- Native AOT, start-up time or allocation rate matter (autoscale bursts, high request rates, edge devices).
- Your organisation can fund a platform team of 2–4 engineers to own the framework.

Choose something else when you need only one of these, need it today, or need capabilities outside the scope listed below.

## Decision guide

Work through the questions in order. The first "yes" that points elsewhere is usually the right answer.

| # | Question | If yes |
|---|---|---|
| 1 | Do you need a commercially supported product with an SLA today? | NServiceBus or MassTransit v9 |
| 2 | Do you need event sourcing on PostgreSQL now? | Wolverine with Marten |
| 3 | Is the core of the problem long-running, human-in-the-loop workflows? | Temporal or Durable Task (Sinew can integrate later) |
| 4 | Do you have millions of stateful entities with in-memory state? | Orleans |
| 5 | Are your services written in many languages sharing one messaging layer? | Dapr, optionally with Sinew's Dapr transport for the .NET services |
| 6 | Do you only need fast in-process dispatch, with no messaging or governance? | Mediator |
| 7 | Do you need in-process dispatch and messaging in one pipeline, with access governance, broker portability or the hyperscale profile? | Sinew |
| 8 | Do you want one MIT-licensed .NET stack for local and messaging today, without governance? | Wolverine |

## Comparison

Licences were checked against each project's licence file, NuGet page and vendor site on 5 December 2026. Licence terms change, so recheck them before a purchasing decision.

**Licence and maturity**

| Framework | Licence | Maturity | Best at |
|---|---|---|---|
| MediatR 13+ | RPL-1.5 or commercial; free Community tier under US$5M revenue | Very high | Simple in-process mediation |
| Mediator | MIT | Medium | Fastest local dispatch |
| DispatchR | MIT | Low to medium | Lightweight local dispatch |
| Wolverine | MIT; the CritterWatch monitoring add-on is commercial in production | Medium to high | One .NET stack for local and messaging; Marten event sourcing |
| MassTransit | v8 Apache-2.0, support ends 31 Dec 2026; v9 commercial, free without support under US$1M revenue | Very high | Enterprise .NET messaging |
| NServiceBus | RPL-1.5 or commercial; free for development and a limited Community edition | Very high | Regulated enterprise messaging with a support contract |
| Brighter | MIT | Medium | Command processor with messaging |
| Dapr | Apache-2.0 | High | Polyglot microservices |
| Orleans | MIT | High | Stateful per-entity scale |
| Temporal, Durable Task | MIT (the older Durable Task Framework is Apache-2.0) | High | Long-running orchestration |
| Sinew (proposed) | To decide | None yet | Governed, portable, high-performance .NET messaging with MediatR ergonomics |

**Capabilities**

| Framework | In-process dispatch | Messaging | Sagas and workflows | Governance |
|---|---|---|---|---|
| MediatR 13+ | Reflection and scanning; no AOT | — | — | — |
| Mediator | Source-generated, AOT | — | — | — |
| DispatchR | DI-driven, low allocation | — | — | — |
| Wolverine | Runtime or pre-generated code; partial AOT | Outbox and inbox; many transports | Sagas | No access manifest |
| MassTransit | Mediator add-on | Outbox; many transports | State machines, routing slips | No access manifest |
| NServiceBus | — | Outbox; many transports | Sagas with strong tooling | Commercial support |
| Brighter | Command processor | Outbox and inbox; several transports | Limited | — |
| Dapr | — (sidecar API) | Pub/sub over many brokers; outbox | Dapr Workflow, actors | Sidecar-level access control |
| Orleans | Virtual actors | Streams | Grain-based | — |
| Temporal, Durable Task | — | — | Durable long-running workflows | — |
| Sinew (proposed) | Source-generated, AOT, zero-allocation target | Outbox, CDC, offset checkpoints; transport SPI including Dapr | Lightweight sagas plus workflow integrations | Access manifest, schema gate, caller identity, agent tools |

## Where Sinew is better, and where it is not

| Versus | Sinew is better at | The alternative is better at |
|---|---|---|
| MediatR | Licence, AOT and allocations, access control, messaging, governance | Familiarity and maturity (the compatibility package covers familiarity) |
| Mediator, DispatchR | Same speed tier plus messaging, sagas and governance | Smaller and simpler if you only need local dispatch |
| Wolverine | Compile-time wiring and Native AOT for the verified packages, explicit interfaces, access and schema governance, per-key ordering with order-preserving retries, reviewed topics, hyperscale profile | Maturity, transport and store breadth today, Marten event sourcing, richer HTTP endpoints |
| MassTransit, NServiceBus | No licence cost, local and messaging in one pipeline, governance | Years of production hardening, saga tooling, commercial support |
| Dapr | Typed contracts checked at build time, outbox atomic with the app's own database, no sidecar hop | Polyglot services and broker breadth; Sinew can use Dapr as a transport |
| Orleans, Temporal | — (different problems) | Per-entity state and long-running workflows; Sinew integrates with them |

## Why an architect would choose it

1. **One governed model** for in-process and cross-service messages. Who can call what (users, services, AI agents) is declared in code, reviewed in CI and enforced at runtime.
2. **Broker and store portability** with identical guarantees, proven by a conformance kit that every adapter must pass.
3. **Scales by configuration.** The same code runs a back-office app at T1 and a peak-sale checkout at T3–T4.
4. **Secure by default.** Internal routes, explicit caller identity, allowlisted wire contracts and a schema-compatibility gate.
5. **Cost.** No per-team licence; AOT density lowers compute.
6. **No lock-in to one ecosystem.** Dapr, Orleans and Temporal plug in rather than compete.

## Why a developer would choose it

1. Two files per feature and a MediatR-like API, plus a compatibility package for existing code.
2. Mistakes appear as build errors with code fixes, not as runtime surprises.
3. The same handler interface for local and remote events.
4. A test host that runs the real pipeline without a broker, and Aspire for local infrastructure.

## When to choose something else

| If you need... | Choose |
|---|---|
| Only fast local dispatch, nothing else | Mediator |
| Services in many languages sharing one messaging layer | Dapr (optionally with Sinew's Dapr transport for the .NET services) |
| Long-running, human-in-the-loop workflows | Temporal or Durable Task |
| Millions of stateful entities with in-memory state | Orleans |
| A commercial support contract today | NServiceBus or MassTransit v9 |
| Event sourcing on PostgreSQL now | Wolverine with Marten |
| Windowed joins and aggregations over streams | Flink or Kafka Streams |

Sinew is not a stream-processing engine, an event store or a workflow engine, and it does not try to become one.

## Feature parity summary

The full matrix lives in the architecture document (section 15.6); it was checked against the MediatR 15 and Wolverine 6 documentation on 5 December 2026. The summary:

**MediatR.** Sinew covers every MediatR feature: request/response, void requests, `Send(object)`, notifications with sequential, parallel or custom publish strategies, streams and stream behaviors, pipeline behaviors, pre- and post-processors, exception handlers and actions, polymorphic handlers, and open-generic handlers. The generic ones are closed at build time over the closed message types written in the project, which is narrower than MediatR's run-time resolution; see [generic handlers](/guide/handlers/#generic-handlers). The compatibility package maps the features it provides; its README lists the gaps. See [migrating from MediatR](/introduction/from-mediatr).

**Wolverine, same features.** Transactional outbox and inbox, partitioned sequential messaging, topic broadcast, broadcast to every instance, scheduled, delayed and recurring messages, request/reply, error actions (retry, cooldown, schedule, pause listener, circuit breaker, discard, fault events), durable and buffered local queues, isolated handlers per event, batch handlers, business-key dedupe, claim check, payload encryption, dead-letter replay, sagas, multi-tenancy, interop with MassTransit, NServiceBus and CloudEvents, and a testing toolkit.

**Where Sinew goes further than Wolverine:**

- per-key lanes instead of shared slots, and retries that keep the order;
- topics declared and reviewed in the manifest;
- pipelines compiled at build time, with Native AOT verified for the core and the packages listed on the [target frameworks page](/introduction/target-frameworks#native-aot-and-trimming);
- open-generic handlers;
- explicit interfaces that suit layered and Clean Architecture codebases;
- access policy, caller identity and a reviewable manifest;
- the hyperscale profile: CDC relay, offset-checkpoint dedupe, admission and load shedding.

**Where Wolverine stays ahead:**

| Area | Wolverine 6 | Sinew (planned) |
|---|---|---|
| Native transports | About 15 | 7 native plus database queues; others through the Dapr adapter |
| Message stores | 8+ plus Marten and Polecat | SQL Server, PostgreSQL, EF Core; Cosmos DB and DynamoDB later |
| Event sourcing | Marten | Not planned; integrate an event store |
| HTTP endpoints | Wolverine.HTTP, very rich | `MapCommand`, `MapQuery`, `MapStream` over minimal APIs |
| Entity loading by attribute | `[Entity]`, 404 when missing | Before hook returning `NotFound`; no attribute loaders |
| Production use | Years | None |

**Nothing breaks at runtime either way.** Without a key, MediatR's licence check only logs warnings, so the case for replacing it is licence compliance plus governance, AOT and messaging. Wolverine is MIT-licensed, so the case for Sinew over Wolverine is governance, AOT, portability and scale, not cost.

## Cost and ownership

Sinew is built and owned by a platform team, not bought. The rough estimate from the architecture:

| Item | Estimate |
|---|---|
| To general availability | 18–24 engineer-quarters |
| Matching Wolverine's messaging feature set | +4–6 engineer-quarters |
| Supporting both .NET 10 and .NET 11 | About +10% test and release effort |
| Realistic total | 22–30 engineer-quarters |
| Steady state | 2–3 engineers |

Compare that against three alternatives: MediatR licences across all teams; MassTransit v9 or NServiceBus licences; and adopting Wolverine plus Mediator. Building is justified only if governance, hyperscale features and portability are needed across many teams.

**Exit ramp.** If the pilot shows Wolverine, MassTransit or Dapr already meets the messaging needs at acceptable cost, Sinew ships as core, policy and manifest only, and those frameworks sit behind the transport interface as a bridge adapter. You keep the governed dispatcher either way.

## Checklist before you decide

- [ ] List the services in scope and how many use MediatR today.
- [ ] Get current licence quotes for MediatR, MassTransit v9 and NServiceBus.
- [ ] Decide whether access governance (manifest, CI diff gate, agent tools) is a requirement or a nice-to-have.
- [ ] List the brokers and stores you run now and expect to run in two years.
- [ ] Estimate peak message rates per service and map them to [scale tiers](/guide/hyperscale/scale-tiers).
- [ ] Check whether you need event sourcing, long-running workflows or polyglot services; if so, plan to integrate those tools.
- [ ] Confirm a platform team can own the framework, including on-call for framework defects.
- [ ] Agree what evidence the pilot must produce before wider rollout.

## Related

- [What is Sinew?](/introduction/what-is-sinew)
- [Migrating from MediatR](/introduction/from-mediatr)
- [Migrating from Wolverine, MassTransit or NServiceBus](/introduction/from-wolverine)
- [Target frameworks](/introduction/target-frameworks)
- [Transports](/guide/transports/)
- [Design overview](/design/)
