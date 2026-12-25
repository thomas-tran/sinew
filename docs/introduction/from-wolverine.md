---
title: "Migrating from Wolverine, MassTransit or NServiceBus"
description: Map the concepts of Wolverine, MassTransit and NServiceBus to what Sinew has built, and run old and new services side by side through the broker with a wire profile.
type: guide
area: introduction
verified: af13b92
---

# Migrating from Wolverine, MassTransit or NServiceBus

::: info Status
Built. Tested on .NET 10 and .NET 11: the pieces this page relies on, namely the outbox and inbox, the consumer host, `Saga<TState>`, scheduling, the Azure Service Bus, Azure Storage Queues and RabbitMQ transports, the PostgreSQL and Entity Framework Core stores, and the `Sinew.Interop` plain-properties wire profile. Verified against: in-memory and container-based tests, the Service Bus emulator, Azurite, a RabbitMQ container and a fake Service Bus client. Not verified: any real broker namespace, and any recorded message from a real Wolverine, MassTransit or NServiceBus system. Not built: a bridge adapter for another framework, envelope mappers for MassTransit, NServiceBus or Wolverine, Kafka and AWS transports, and the features listed under [Not built](#not-built). Everything this page says about Wolverine, MassTransit and NServiceBus comes from their public documentation and was not re-checked here; check their documentation for the version you run. This guide has not been tried on a real solution.
:::

This page is for teams that already run a .NET messaging framework. It maps their concepts to Sinew, says which of them Sinew has not built, and describes the one coexistence approach that exists: services on both frameworks exchange messages through a shared broker, with Sinew reading and writing the other side's message shape through a wire profile. There is no in-process bridge.

## Prerequisites

- A decision on the broker. Sinew has three real transports: Azure Service Bus (queues, topics, subscriptions, sessions), Azure Storage Queues and RabbitMQ (queues and fan-out exchanges). If you run Kafka or Amazon SQS today, Sinew cannot replace that transport yet.
- A decision on the store. Sinew has PostgreSQL and Entity Framework Core (SQL Server and PostgreSQL) stores, and an in-memory store for tests.
- A list of the message types that cross a service boundary, with the exact names and properties the other side reads. Plain-properties interop depends on it.

## Concept mapping

Each row names the Sinew member that exists. "Not built" means nothing equivalent exists.

**Dispatching and handlers**

| Concept in the other frameworks | Sinew |
|---|---|
| Wolverine `IMessageBus.InvokeAsync`, in-process request | `IDispatcher.SendAsync` or `TrySendAsync` (returns a `DispatchResult`) |
| Publishing an event in process | `IDispatcher.PublishAsync` with an `IEvent` |
| Publishing across services | `IDispatcher.PublishAsync` of an `IIntegrationEvent`, staged in the outbox; `IDirectPublisher` for a send with no database transaction |
| Handler found by naming convention (Wolverine), consumer class (MassTransit `IConsumer<T>`, NServiceBus `IHandleMessages<T>`) | `ICommandHandler<,>`, `IQueryHandler<,>`, `IEventHandler<T>`, found by the source generator at build time |
| Middleware, `Before` and `After` methods, filters, NServiceBus behaviors | `IBeforeHandler<T>`, `IAfterHandler<,>`, `IFinallyHandler<T>`, `IBehavior<,>`, `[Use]` and `[assembly: ApplyBehavior]` |
| Wolverine cascading messages (return values) | Not built. Call `IDispatcher` or stage through the outbox. |
| Request/reply over the broker | Not built |
| Topic publish, broadcast to every instance | Not built |
| Tenant-scoped sends | Not built |

**Messaging**

| Concept | Sinew |
|---|---|
| Transactional outbox and inbox | `Sinew.Messaging`: outbox, relay, inbox; stores `UsePostgreSql(...)` and `UseEntityFrameworkCore<TContext>()` |
| Consumer registration | `SinewMessagingBuilder.Subscribe(destination, consumer, configure)` and `UseHost(...)` |
| Batch consumers | `IBatchHandler<T>`, registered by the generated module, with `SubscribeBatch<T>` |
| Per-key ordering (Wolverine partitioning, Service Bus sessions) | `SubscriptionOptions.OrderedByKey`, with a transport that declares ordering; see [ordered processing](/guide/messaging/ordered-processing) |
| Scheduled and delayed messages | `IMessageScheduler.ScheduleAsync` and `CancelScheduledAsync`; recurring schedules with `RecurringSchedule` |
| Error policies, retries | `IFailurePolicy`, `FailurePolicies.ExponentialRetry`, `BrokerManaged`, `Custom`. No circuit breaker. |
| Dead-letter and replay | `QuarantineService` (`ListAsync`, `GetAsync`, `ReplayAsync`, `DiscardAsync`), `MapSinewQuarantine` endpoints and `sinew quarantine list`, `show`, `replay`, `discard` |
| Sagas | `Saga<TState>` and `SagaDefinition<,>`. Handlers are synchronous; `Send`, `Publish`, `Schedule` and `Complete` are recorded and applied in the same transaction as the state. See [lightweight sagas](/guide/messaging/lightweight-sagas). |
| MassTransit state machines and routing slips; NServiceBus saga data and timeouts API | Not built. `Saga<TState>` is the only workflow construct. |
| Local queues | Not built |
| Claim check | `UseAzureBlobClaimCheck`, or `UseClaimCheck` with your own store ([guide](/guide/durability/claim-check)) |
| Message encryption | `[Encrypted]` on the message, or `AddContract<T>(..., encrypt: true)`, with an `IMessageKeyProvider`; see [encryption](/guide/security/encryption) |
| Idempotent receive | Inbox dedupe (`DedupeStrategies`), `IdempotentExecutor`, `.WithIdempotency()` on HTTP routes |

**Tooling and tests**

| Concept | Sinew |
|---|---|
| Wolverine `describe`, `check-env`, `codegen` | `sinew manifest`, `sinew explain`, `sinew topology` for a file the service writes, and `sinew environment check`, which checks the SDK, runtimes and package versions and no broker or database (`Sinew.Tool`). No code generation step: the source generator runs in the build. |
| Resource setup by the framework | Service Bus topology mode: `Existing` (default, creates nothing and checks at start), `CreateMissing` (explicit), `ExistingUnchecked` |
| Test harness | `Sinew.Testing` (`TestHost`, `FakeDispatcher`, `TestCaller`, `MessageLog`). `TestHost` can run the consumer host, and `WaitForSettlementAsync` on the in-memory transport waits for a consumed message ([testing](/guide/testing#testing-messaging)); `Sinew.Testing.Conformance` for transports and stores |

## Not built

These exist in the other frameworks and have no Sinew implementation. Keep them in the old framework, replace them with something else, or do not migrate that flow:

- Transports other than Azure Service Bus, Azure Storage Queues, Azure Event Hubs, RabbitMQ and in-process. No Kafka, Amazon SQS or SNS, Google Pub/Sub or Dapr.
- Stores other than PostgreSQL, Entity Framework Core and Cosmos DB. No DynamoDB or event store.
- Request/reply, topic publish, broadcast to every instance, local queues, per-tenant routing, cascading messages.
- Envelope mappers for MassTransit, NServiceBus or Wolverine. Only the plain-properties profile and CloudEvents exist.
- A bridge adapter that hosts the other framework behind Sinew's transport interface.
- Migration tooling of any kind.

## Run both frameworks through the broker

You can move one flow at a time if the two sides agree on the message shape on the broker. Sinew writes CloudEvents by default. A system that cannot read CloudEvents reads plain application properties instead, which Sinew produces with `PlainPropertiesProfile` on the routes that need it.

1. Pick one flow, for example Orders publishes `orders.order-placed` and the old service consumes it.
2. Write the Sinew contract with the wire name the old side expects. Names you send are lower case; a name that only arrives from the other system keeps its own spelling with `inboundOnly: true`.
3. Give that destination a plain-properties profile with the property names the old side reads:

<<< @/../samples/DocSamples/Interop.cs#configure-partner-route{csharp}

4. Stop publishing the flow from the old framework and start it from Sinew. Keep the old consumer running.
5. Read a message from the broker with the old SDK and check it: plain string properties, subject, correlation ID, JSON body. The golden-message tests in `tests/Sinew.Interop.Tests` make this check against a non-Sinew reader on a fake namespace.
6. When no old consumer remains, remove the profile from that route if you want CloudEvents again.

Limits of this approach, from the [wire profiles guide](/guide/messaging/wire-profiles-and-interop#limits):

- The acceptance tests use invented messages, not recordings from a real system. A pass does not show that a real partner reads and writes correctly.
- The plain-properties profile cannot carry an encrypted payload. Use CloudEvents on routes with an encrypted contract.
- Azure Storage Queues carries headers and payload only, so subject-based type resolution needs Service Bus.
- Sinew delivers at least once. A duplicate reaches a consumer that does not dedupe.

## Migrate a consumer

The steps are the same whichever framework the consumer comes from.

1. Define the message as a record with `[Message("name", Version = n)]` and register it with `AddContract<T>(...)`.
2. Implement `IEventHandler<T>` (or `ICommandHandler<,>`) and move the body across. An `IEventHandler<T>` receives only the message. Code that needs the message ID, correlation ID, causation ID or business key wires its own consumer with `MessageConsumer.Handle<T>`, which passes a `ConsumeContext` (see [headers and metadata](/guide/messaging/headers-and-metadata#what-a-handler-can-read)).
3. Subscribe with `Subscribe(destination, consumer, configure)`. Pick a failure policy from `FailurePolicies` to match the old retry settings. There is no exact mapping for every policy rule; compare delay and attempt count.
4. Decide dedupe. The consumer host records inbox entries in the store transaction; the handler's own writes join that transaction when it uses the same store.
5. Run the flow against the in-memory transport and `Sinew.Testing`, then against the broker in a test environment.

[Consumer host](/guide/messaging/consumer-host) and [consumer and inbox](/guide/messaging/consumer-and-inbox) describe the behaviour.

## Behavioural differences to check

| Area | Check |
|---|---|
| Delivery | At least once. A handler's writes in the inbox transaction are effectively once; side effects outside it are not. |
| Ordering | Needs `OrderedByKey` and a transport that supports it. Storage Queues has no ordering. |
| Message identity | Message, correlation and causation IDs are strings of 1 to 128 characters. A longer ID is refused at staging. |
| Saga state | Saga handlers are synchronous with no I/O. Port async saga code to commands handled elsewhere. |
| Outbox | Order is commit order. An unreadable outbox row blocks its own shard until an operator acts, or is parked when the [outbox quarantine](/guide/durability/quarantine#outbox-rows) is on. |

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| A message is rejected as `UnknownContract` | The type name on the wire matches no registered contract | Register the contract; use `inboundOnly: true` for a name written by the other system |
| A message is rejected as `InvalidEnvelope` | The profile cannot read it: no ID, or two type sources that disagree | Check the property names in `PlainPropertiesOptions` against a real message |
| Startup fails naming a wire profile | A profile was set for a destination that no contract uses | Fix the destination spelling |

## Security considerations

A message that arrives from a broker is handled with a workload caller and reaches only handlers of registered contracts. The contract allowlist means an unknown type from a partner is rejected, not guessed. Check the other framework's message bodies for personal data before you log them.

## Limits and non-goals

- No migration tooling and no in-process bridge exist.
- Feature parity with Wolverine, MassTransit or NServiceBus is not claimed; the [Not built](#not-built) list is the gap. For the wider comparison see [Choosing Sinew](/introduction/choosing).
- Nothing here was verified against a real broker namespace or a real third-party recording.

## Related

- [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) and [interop acceptance suite](/guide/messaging/interop-acceptance)
- [Azure Service Bus](/guide/transports/azure-service-bus)
- [Consumer lifecycle](/guide/messaging/consumer-lifecycle)
- [Migrating from MediatR](/introduction/from-mediatr)
- [Migrating from MassTransit](/introduction/from-masstransit)
- [Migrating from Mediator.Net](/introduction/from-mediator-net)
