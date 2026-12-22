---
title: Migrating from MassTransit
description: Move a MassTransit service to Sinew one flow at a time, with the concepts mapped, the wire format question settled, and the gaps named.
type: guide
area: introduction
verified: 29dc43b
---

# Migrating from MassTransit

::: info Status
Built. Tested on .NET 10 and .NET 11: every Sinew member this page names, and the plain-properties wire profile it uses for coexistence (the compiled samples are in `samples/DocSamples`). Verified against: in-memory and container-based tests, the Service Bus emulator, Azurite and a fake Service Bus client. Tried once, on an open-source MassTransit saga sample moved to Sinew with the in-memory transport and a real SQL Server (see [What was tried](#what-was-tried)). Not verified: any real broker namespace, any message recorded from a real MassTransit system, and a production MassTransit solution moved end to end. Not built: an envelope mapper for MassTransit's own message format, state machines, routing slips, request clients, and the transports and stores listed under [What Sinew does not have](#what-sinew-does-not-have). Everything this page says about MassTransit comes from its public documentation and was not re-checked against your version; check its documentation first.
:::

This page is for a team with a MassTransit service that wants to move to Sinew. It does not migrate code for you. It shows what each MassTransit concept becomes, the one way two services on different frameworks can share a broker while you move, and the features you must keep elsewhere. The wider comparison with Wolverine and NServiceBus is on [Migrating from Wolverine, MassTransit or NServiceBus](/introduction/from-wolverine).

## Decide first

- **The transport.** Sinew has Azure Service Bus, Azure Storage Queues and RabbitMQ. If the service runs on Amazon SQS, Kafka or ActiveMQ, Sinew cannot replace that transport. Stop here for that service. On RabbitMQ, Sinew reads and writes queues you name; it does not use MassTransit's message-type exchanges, so sharing one broker with a MassTransit service is not covered here and was not tried.
- **Changing the broker.** Moving from RabbitMQ to Service Bus, or any other change of broker, means the old and new code cannot share a broker. The side-by-side steps below assume one broker. Move every service that exchanges messages in one step, or bridge the two brokers yourself.
- **Azure Service Bus access.** Sinew signs in to Service Bus with Microsoft Entra ID only; there is no connection string or shared access key. The default topology mode creates nothing, so every queue must exist before the host starts, and the start-up check needs a role that can read entities. Use `CreateMissing` only where the application may create them ([Service Bus](/guide/transports/azure-service-bus)).
- **The store.** Sinew has PostgreSQL and Entity Framework Core (SQL Server and PostgreSQL) stores. MassTransit's MongoDB, Redis, Dapper and Marten persistence has no equivalent. If your business data is in a store Sinew has no adapter for, add a PostgreSQL or SQL Server store for the outbox and inbox next to it. A write to the other store cannot join the inbox transaction, so make that handler idempotent. The Entity Framework Core store needs EF Core 10.0.15 or later.
- **The licence of what you leave.** MassTransit v8 is Apache-2.0 and v9 is a commercial product, with official maintenance of v8 ending after 2026, according to the [MassTransit v9 announcement](https://masstransit.io/introduction/v9-announcement). Sinew is Apache-2.0. Check the current terms yourself before you plan around either date.
- **Sagas.** MassTransit state machines (`MassTransitStateMachine<T>`) have no automatic Sinew equivalent. Sinew has `Saga<TState>`, a smaller construct, and a simple orchestration can be rewritten as one (see the mapping below). `SubscribeSagas` runs it in the consumer host ([lightweight sagas](/guide/messaging/lightweight-sagas)). Leave complex flows, with timeouts, composite events or routing slips, in MassTransit until you have redesigned them.

## Concept mapping

| MassTransit | Sinew |
|---|---|
| `IConsumer<T>` | `IEventHandler<T>` (or `ICommandHandler<,>`), found by the source generator at build time. See [handlers](/guide/handlers/) |
| `ConsumeContext<T>.Message` | The handler's message argument |
| `MessageId`, `CorrelationId`, `ConversationId` on the context | An `IEventHandler<T>` receives only the message. A consumer you wire yourself with `MessageConsumer.Handle<T>` gets a `ConsumeContext` with the envelope `Header` (message ID, correlation ID, causation ID) and `DeliveryCount`. IDs are strings of 1 to 128 characters. See [headers and metadata](/guide/messaging/headers-and-metadata#what-a-handler-can-read) |
| `IPublishEndpoint.Publish`, `ISendEndpoint.Send` | `IDispatcher.PublishAsync` of an `IIntegrationEvent`, staged in the outbox; `IDirectPublisher` when there is no database transaction. A contract has one destination, so one message type cannot be sent to queues chosen per call. `PublishAsync` needs a caller: inside a consumer handler the host sets one; elsewhere, set one first (see below) |
| Message type and URN (`urn:message:Namespace:Type`) | `[Message("orders.order-placed", Version = 1)]` and `AddContract<T>(...)`. The wire name is yours; renaming the record does not break receivers |
| Endpoint and queue naming conventions | An explicit `destination` on each contract and `Subscribe(destination, consumer, ...)` |
| Bus outbox (`AddEntityFrameworkOutbox`, `UseBusOutbox`) and consumer inbox | Outbox, relay and inbox in `Sinew.Messaging`. You stage the event in the same store transaction as your data |
| `UseMessageRetry` (immediate, interval, exponential) | `FailurePolicies.ExponentialRetry`, `BrokerManaged`, or `Custom`. No circuit breaker |
| `_error` and `_skipped` queues | Quarantine in your database for a message the consumer rejects, listed and replayed with `sinew quarantine` or `QuarantineService`. On Service Bus, `BrokerManaged` leaves it to the broker's dead-letter queue |
| Message scheduler | `IMessageScheduler.ScheduleAsync` and `CancelScheduledAsync`; recurring schedules with `RecurringSchedule` |
| `PrefetchCount`, `ConcurrentMessageLimit` | `SubscriptionOptions.MaxInFlight` |
| Partitioning, session-based ordering | `SubscriptionOptions.OrderedByKey` on a transport that supports it |
| Batch consumers | `IBatchHandler<T>`, registered by the generated module, with `SubscribeBatch<T>` |
| Filters, `UseConsumeFilter` | `IBeforeHandler<T>`, `IAfterHandler<,>`, `IBehavior<,>`, `[Use]` |
| Request client (`IRequestClient<T>`) | Not built over a broker. In process, `IDispatcher.SendAsync` returns a response |
| `MassTransitStateMachine<T>` | `Saga<TState>` and a `SagaDefinition`. `CorrelateById` or `CorrelateBy` becomes the correlation function of the definition. `Initially` and `During(state)` become a guard on a stage field of the state, and `TransitionTo` an assignment to it. `Send(new Uri("queue:..."))` becomes `Send(message)`, which goes to the contract's destination. `Finalize` becomes `Complete()`, which keeps a tombstone (7 days by default) instead of deleting the row. State is stored as one JSON value, not as columns. An event that arrives in the wrong stage is ignored by your guard; MassTransit faults it |
| Routing slips | Not built |
| Message encryption | `[Encrypted]` on the message, or `AddContract<T>(..., encrypt: true)`, with an `IMessageKeyProvider` |
| Test harness | `TestHost` in `Sinew.Testing` runs local dispatch, and the consumer host too after `StartHostedServicesAsync`. Give each service its own `TestHost` on one shared `InMemoryTransport`, and wait with `WaitForSettlementAsync` instead of polling ([testing](/guide/testing#testing-messaging)). `FakeDispatcher` tests a handler on its own. There is no typed `Consumed.Any<T>()`: the wait matches on the settlement, its queue and its headers |

## What Sinew does not have

Keep these in MassTransit, replace them, or do not migrate that flow:

- Transports other than Azure Service Bus, Azure Storage Queues, RabbitMQ and in-process delivery.
- Request/reply over the broker, topic broadcast to every instance, local queues, per-tenant routing.
- State machines, routing slips, saga persistence other than `Saga<TState>`.
- A mapper for MassTransit's own envelope (see the next section).
- Migration tooling of any kind.

## The message format on the wire

This decides whether the two systems can talk while you move.

MassTransit's default serializer writes a JSON envelope with the content type `application/vnd.masstransit+json`, which carries the message type as a URN and the message in a `message` property. Sinew does not read that envelope. Its own formats are CloudEvents and a plain-properties profile.

MassTransit can write the plain JSON body instead. Its documentation describes `UseRawJsonSerializer`, with `RawSerializerOptions.AddTransportHeaders` to add the message ID and correlation ID as transport headers, and `UseRawJsonDeserializer` for the receive side. A raw JSON message is an ordinary `application/json` body, which Sinew can read through its plain-properties profile.

So the order is:

1. In the MassTransit service, switch the flow you are moving to raw JSON, and check what a message looks like on the broker with a tool that is not MassTransit.
2. In Sinew, write the contract with the same wire name and give the destination a plain-properties profile with the property names your partner reads:

<<< @/../samples/DocSamples/Interop.cs#configure-partner-route{csharp}

3. Stage events with string IDs when the other side uses IDs that are not GUIDs:

<<< @/../samples/DocSamples/Interop.cs#stage-with-string-ids{csharp}

Test this against a recorded message from your own system. The acceptance tests in this repository use invented messages, not recordings from MassTransit, so a pass there does not show that your messages round-trip. Details and limits: [wire profiles and interop](/guide/messaging/wire-profiles-and-interop).

## Move one flow

1. **Pick a flow with one publisher and few consumers**, for example `OrderPlaced`. Do not start with a saga.
2. **Write the contract.** The wire name is what the other side reads today.

<<< @/../samples/DocSamples/MessagesPage.cs#integration-event{csharp}

3. **Write the handler** and subscribe to the destination. `Subscribe` needs `UseHost()`, and each consumer name must be unique because it keys the inbox. Move the body of `Consume` across. A handler that did several things should still do them; Sinew changes how the message arrives, not what the handler does.

<<< @/../samples/DocSamples/GettingStarted.cs#event-handler{csharp}

4. **Choose the failure behaviour.** Match the old retry settings with a policy. There is no exact mapping for every MassTransit retry or redelivery rule, so compare the delay and the attempt count:

<<< @/../samples/DocSamples/Lifecycle.cs#exponential-retry{csharp}

5. **Decide where a failed message goes.** MassTransit moves it to an `_error` queue. Sinew can keep it in your database for an operator:

<<< @/../samples/DocSamples/Lifecycle.cs#quarantine-subscription{csharp}

Then list and replay it with `sinew quarantine` (see [quarantine](/guide/durability/quarantine#command-line-and-endpoints)).

6. **Run both sides side by side.** The old consumer keeps reading. Compare what each side did with the same message before you stop the old publisher.
7. **Move the next flow.** When no MassTransit consumer remains for a queue, remove it.

## What was tried

The guide was followed once on an open-source MassTransit sample, an order saga across Order, Stock and Payment services on RabbitMQ and MongoDB, with five consumers and one state machine. It was moved to Sinew `1.0.0-rc.1.3` with Azure Service Bus configured for the real run and the in-memory transport in the tests. The result builds with no warnings, and its 8 tests pass: three end-to-end order flows (completed, payment failure with stock rollback, short stock) against a real SQL Server, three handler tests with `FakeDispatcher`, and two for the messaging database.

The limits: the trial used `1.0.0-rc.1.3`, which has no RabbitMQ transport (it is new in `1.0.0-rc.2`), and it was not repeated on RabbitMQ. Nothing ran against Service Bus, MongoDB or RabbitMQ, and the four service entry points were compiled but not started. MongoDB stayed, outside the inbox transaction. A finished saga is kept instead of deleted, a stage-guarded event is ignored where MassTransit faults it, and no saga timeout was added. The tried sample is one small solution; a larger one will meet more of the differences above.

## Behavioural differences to check

| Area | Check |
|---|---|
| Delivery | At least once, as in MassTransit. The handler's writes in the inbox transaction are effectively once; a side effect outside it can run twice. With the Entity Framework Core store, turn on `ShareContextWithHandlers` ([guide](/guide/stores/entity-framework-core#inject-the-context-into-the-handler)), so a `DbContext` injected into the handler is the transaction's. It is off by default: the injected context is then a different instance and its writes commit outside the inbox transaction, with no error |
| Outbox | Sinew stages in your store transaction. There is no bus outbox that intercepts `Publish` for you: you stage explicitly |
| Redelivery and `_error` | A rejected message is parked in the quarantine table, not in a queue. Storage Queues has no dead-letter queue at all. The default policy is 5 attempts with exponential backoff, then reject; MassTransit with no retry configured sends a failure to `_error` at once |
| Consumer concurrency | `MaxInFlight` defaults to 1. Raise it per subscription; ordered subscriptions need `OrderedByKey` and a transport with ordering. Storage Queues has none |
| Message identity | A message ID longer than 128 characters is refused at staging |
| Saga state | Saga handlers are synchronous and do no I/O. Port async saga code to commands handled elsewhere. A finished saga, failed or not, is kept as a tombstone for the saga retention (7 days by default) |
| A dispatch with no caller | An endpoint with no authenticated user, a controller or hand-written endpoint without `app.UseSinewCaller()`, and a background job have no caller, and `PublishAsync` of an integration event is denied with `no-caller-context`. A web host calls [`UseSinewCaller()`](/guide/http#controllers-and-hand-written-endpoints). A job sets one first with `ICallerContextAccessor.Set(CallerContext.System("order-api"))` ([access](/guide/security/access)) |
| Naming | Queue names are explicit. Check the destination spelling of every contract |

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| A message is rejected as `UnknownContract` | The type name on the wire matches no registered contract | Register it; use `inboundOnly: true` for a name only the other system writes |
| A message is rejected as `InvalidEnvelope` | The profile cannot read it. It is probably still the MassTransit envelope | Switch the sender to raw JSON, or read the message with a profile that matches what is on the broker |
| Startup fails naming a wire profile | A profile was set for a destination no contract uses | Fix the destination spelling |
| Messages arrive twice | The broker redelivers, or two relays raced | Check the handler uses the inbox transaction. See [failure behaviour](/guide/operations/failure-behaviour) |

## Security considerations

A message from a broker is handled with a workload caller and reaches only handlers of registered contracts, so an unknown type from a partner is rejected, not guessed. Check what MassTransit writes into message headers (conversation and initiator IDs, host information) before you copy headers anywhere. The quarantine endpoints need an authorization policy you name; they are not open by default.

## Limits and non-goals

- No migration tooling and no in-process bridge between the frameworks exist.
- Parity with MassTransit is not claimed. The [What Sinew does not have](#what-sinew-does-not-have) list is the gap; the wider comparison is [Choosing Sinew](/introduction/choosing).
- Nothing here was verified against a real broker namespace, a recording from a real MassTransit system or a production MassTransit solution.

## Related

- [Migrating from Wolverine, MassTransit or NServiceBus](/introduction/from-wolverine)
- [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop)
- [Consumer lifecycle](/guide/messaging/consumer-lifecycle)
- [Quarantine](/guide/durability/quarantine)
- [Azure Service Bus](/guide/transports/azure-service-bus)
- [RabbitMQ](/guide/transports/rabbitmq)
- [Consumer host](/guide/messaging/consumer-host)
- [Publishing integration events](/guide/messaging/publishing-integration-events)
- [Entity Framework Core store](/guide/stores/entity-framework-core)
- [Lightweight sagas](/guide/messaging/lightweight-sagas)
- [Testing](/guide/testing)
