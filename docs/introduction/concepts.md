---
title: "Concepts"
description: The vocabulary of Sinew, from messages and handlers to the outbox, the inbox and sagas, each tied to the code that exists.
type: concept
area: introduction
verified: 5457b84
---

# Concepts

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: in-process fakes, PostgreSQL 17.6, SQL Server 2022, Azurite and the Service Bus emulator. Not verified: any real cloud service. Not built: rate limiting, an after-commit hook, `PublishToTopicAsync`, scheduling methods on `IDispatcher`, request/reply, MCP bindings, `[OrderingKey]` on a property, a Kafka transport. The full list is in [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md).
:::

This page is the vocabulary used across the documentation. Terms link to the [glossary](/reference/glossary).

## Definition

A Sinew application sends **messages** through an `IDispatcher` to **handlers**, under an **access** policy, through a **pipeline**. Integration events can leave the process through an **outbox** and reach another service's **consumer**.

## Context

A feature developer uses messages, handlers, the dispatcher, access and behaviors. A platform engineer configures the store, the transport, the relay and the consumer host. Without these concepts separated, in-process calls and broker messages end up with different error handling and no shared access rule.

## Concepts

### Messages

A message is an immutable record. Its interface decides how it is handled.

| Interface | Meaning | Handlers | Leaves the process? |
|---|---|---|---|
| `IQuery<TResult>` | Read data | Exactly one | No |
| `ICommand`, `ICommand<TResult>` | Change state | Exactly one | No |
| `IEvent` | Something happened; code in this service may react | Zero or more | No |
| `IIntegrationEvent` | Something happened; other services may react | Local handlers are not called; consumers handle it | Yes, through the outbox |
| `IStreamQuery<TItem>` | Read a sequence of items | Exactly one | No |

An integration event carries `[Message("orders.order-placed", Version = 1)]`, the wire name and version used by routing and the manifest, so the .NET type can be renamed. Outbound names must be lower case. See [messages](/guide/messages) and [publishing integration events](/guide/messaging/publishing-integration-events).

### Handlers

A handler implements `ICommandHandler<,>`, `IQueryHandler<,>`, `IEventHandler<>` or `IStreamQueryHandler<,>`. Handler methods are named `HandleAsync`, take the message and a `CancellationToken`, and return a `ValueTask` (an `IAsyncEnumerable<T>` for a stream query). The source generator finds handlers at build time; there is no assembly scanning. A command or query with no handler is the build error `SNW0001`, with two handlers `SNW0002`. The handler runs in the caller's DI scope. See [handlers](/guide/handlers/).

### The dispatcher

| Method | Use |
|---|---|
| `SendAsync` | Run a command or query; throws `DispatchFailedException` on an expected failure |
| `TrySendAsync` | Same, but returns a `DispatchResult<T>` carrying a `DispatchProblem` instead of throwing |
| `PublishAsync` | Publish an event: local handlers for `IEvent`, the outbox for `IIntegrationEvent` |
| `StreamAsync` | Run a stream query |

Scheduling is a separate service, `IMessageScheduler`: see [scheduling](/guide/messaging/scheduling).

### Access and caller identity

A message without `[Access]` is internal: only in-process code may send it. `[Access(Policy = ..., Callers = ...)]` lets the listed `CallerKinds` reach the route. The default `Callers` is `User | Service | Workload`; `Agent`, `Device` and `System` must be listed explicitly. Every dispatch has a `CallerContext`. Hosted code without a user uses `CallerContext.System(reason)`, the ASP.NET Core adapter builds user and service callers, and the consumer host runs handlers as `Workload`. See [access](/guide/security/access).

### The pipeline

| Stage | What it does |
|---|---|
| Admission | Rejects a cancelled token, a nested dispatch that is too deep (`SinewOptions.MaxNestingDepth`) and a caller whose deadline has passed |
| Access guard | Checks the caller kind and policy |
| Validation | `IValidator<TMessage>`; `Sinew.Validation` adds an adapter over `Microsoft.Extensions.Validation` |
| Resource authorizer | Optional `IResourceAuthorizer<TMessage>` for checks that need data |
| Behaviors | Your `IBehavior<TMessage, TResult>` code, ordered, struct-based |
| Hooks and handler | `IBeforeHandler`, the handler, `IAfterHandler`, `IFinallyHandler` |

See [middleware](/guide/handlers/middleware) and [validation](/guide/handlers/validation).

### Outbox, relay and inbox

`PublishAsync` of an integration event writes an outbox row in the caller's store transaction, so the event exists only if the business change committed. The **relay** sends committed rows to the transport and marks them sent. The consumer writes an **inbox** record in the same transaction as the handler's writes, so a redelivered message is handled once. See [outbox and relay](/guide/messaging/outbox-and-relay) and [consumer and inbox](/guide/messaging/consumer-and-inbox).

### Sagas

`Saga<TState>` handlers are synchronous methods that update state and call `Send`, `Publish`, `Schedule` or `Complete`. The framework saves the state and stages the messages in one transaction. A timeout is a scheduled message, registered with `AddSagaTimeouts`. See [sagas](/guide/sagas).

### Platform concepts

| Concept | Meaning | Configured with |
|---|---|---|
| Transport | Broker adapter | `UseInMemoryTransport`, `UseAzureStorageQueues`, `UseAzureServiceBus`, `UseRabbitMq` |
| Message store | Outbox, inbox, sagas, receipts and quarantine in your database | `UseInMemoryStore`, `UsePostgreSql`, `UseEntityFrameworkCore<TContext>` |
| Consumer host | Hosted services: relay, receivers, maintenance | `UseHost` |
| Manifest | Reviewable list of routes and access levels | `dotnet sinew manifest` |

Each transport declares capabilities (ordering, deduplication, delay, dead letter, lease renewal, size). The host refuses to start when a subscription asks for ordered processing from a transport that cannot order.

## How it works

1. A caller sends a message with `IDispatcher`.
2. The pipeline checks admission, access and validation, then runs behaviors and the handler. Local dispatch stores nothing.
3. For an integration event, the event is staged in the outbox in the caller's transaction. Staging is atomic with the business write.
4. The relay sends it after commit. Delivery is at least once.
5. A consumer reads it, checks the inbox and runs `IEventHandler<T>`. Effects in the handler's transaction happen once.

![Containers of the Aspire shop sample: the order service, inventory and notification services, PostgreSQL and Azurite, and the messages between them.](/diagrams/09a-aspire-shop-containers.svg)

<DiagramInteractive name="09a-aspire-shop-containers" />

### Reading the diagram

Boxes are processes and containers. Arrows are calls or messages and are labelled with what travels. Read from the HTTP client to the order service, then through the outbox to the consumers. The point to take away: each service owns its database and talks to the others only through messages.

| Component | Role | Data it holds |
|---|---|---|
| Order API | Accepts orders, stages events | Orders, outbox |
| Inventory | Reserves stock from events | Stock, inbox |
| Notifications | Runs the order saga | Saga state |
| PostgreSQL, Azurite | Store and queue | Rows and queue messages |

## Using it

A query and its handler, from the compiled getting-started sample:

<<< @/../samples/DocSamples/GettingStarted.cs#query{csharp}

The walk-through is in [getting started](/introduction/getting-started).

## Configuration

See the [configuration reference](/reference/configuration).

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you do |
|---|---|---|---|
| Crash between commit and send | The relay sends the row on restart | At least once | Nothing |
| Crash after send, before mark | Sends again with the same message ID; the inbox drops the duplicate | Effects once | Keep effects in the handler's transaction |
| Handler throws | The failure policy retries, then rejects; quarantine can keep the message | Not lost | See [failure behaviour](/guide/operations/failure-behaviour) |

## Security considerations

Routes are internal by default, and caller kinds are checked on every dispatch. Message bodies can be encrypted; Sinew does not hold keys. See [security design](/design/security).

## Limits and non-goals

Not exactly once, not a workflow engine. Message and correlation IDs are strings of 1 to 128 UTF-16 code units. Not verified: any real cloud service.

## Operations

Metrics and spans are listed in the [metrics reference](/reference/metrics) and [telemetry](/guide/messaging/telemetry).

## Compare and choose

See [choosing Sinew](/introduction/choosing).

## Related

- [Getting started](/introduction/getting-started)
- [Handlers](/guide/handlers/)
- [Messaging overview](/guide/messaging/)
- [Durability](/guide/durability/)
