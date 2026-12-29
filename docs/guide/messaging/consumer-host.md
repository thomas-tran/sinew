---
title: Consumer host
description: The hosted services that run the relay, receivers and maintenance.
type: guide
area: messaging
verified: 5457b84
---

# Consumer host

::: info Status
Built and tested on the in-memory, PostgreSQL and EF Core stores, with the in-process, Azure Storage Queues (Azurite) and Azure Service Bus (fake client and emulator) transports. Not verified against a real broker service. The decisions are in [ADR M3](/adr/M3-consumer-host).
:::

The consumer host is a set of hosted services. Together they run the outbox relay, the receivers of your subscriptions and a maintenance loop, and they stop them in order when the application stops. They use only `Microsoft.Extensions.Hosting` abstractions, so they run under the generic host, ASP.NET Core or a worker service. Without `UseHost()` nothing runs in the background and you drive `OutboxRelay` yourself.

::: tip Hooks, failure policies, store-less consumers and quarantine
They are on their own page: [consumer lifecycle](/guide/messaging/consumer-lifecycle).
:::

The sample is `samples/OutboxShop`; `OutboxShopSampleTests` runs it against PostgreSQL.

## Configure it

Configuration goes through the same builder as the rest of messaging. `Subscribe` names a destination and a consumer; `UseHost` turns the hosted services on.

<<< @/../samples/OutboxShop/ShopDatabase.cs#register-shop{csharp}

- The consumer name keys the inbox. A message is recorded once per consumer name, so two subscriptions with one name would drop each other's messages as duplicates. `Subscribe` throws on a repeated name.
- `Subscribe` needs `UseHost()`, and the destination must belong to a registered contract. Both are checked when the services are registered, not at the first message.
- `SubscriptionOptions` sets `MaxInFlight` (default 1), `OrderedByKey`, `UseMessageStore`, `Dedupe`, `FailurePolicy`, `MaxDeliveryAttempts` (5), `RetryBaseDelay` (1 s), `RetryMaxDelay` (30 s), the `OnSucceeded` and `OnFailed` hooks, `QuarantineRejected` and `HookLeaseRenewInterval` (10 s). The hooks, policies and quarantine are on the [consumer lifecycle](/guide/messaging/consumer-lifecycle) page and ordering is on [ordered processing](/guide/messaging/ordered-processing).
- `MessagingHostOptions` sets `RunRelay`, `RunReceivers` and `RunMaintenance` (all on by default), `RunRecurring` (off by default, see [scheduling](/guide/messaging/scheduling#recurring-messages)), `ShutdownTimeout` (25 s), `MaintenanceInterval` (1 minute), `SagaPurgeBatchSize` (500), `BacklogSampleInterval` (15 s) and the receiver restart settings (see [Receiver restart](#receiver-restart)). Switch the relay off on a process that should only consume, and the receivers off on one that should only send.

## Handle integration events

For every contract of a subscription's destination that has an `IEventHandler<T>` in this service, the host calls the handler. Each delivery runs in its own DI scope with a `Workload` caller named after the consumer. The user on the envelope is not used as the caller. The scope's `StoreTransactionAccessor` holds the consumer's store transaction, so a handler's own writes, and anything it publishes, commit together with the inbox record.

<<< @/../samples/OutboxShop/Inventory.cs#inventory-consumer{csharp}

The call goes through the route the source generator emitted for the event, so handling a message does not look handlers up by reflection. A contract with no `IEventHandler<T>` in the service is not handled by that subscription: its messages are rejected as having no handler, and the rejection is counted. Handlers registered by hand with `MessageConsumer.Handle<T>` still work when you create the consumer yourself.

## Start and stop

<<< @/../samples/OutboxShop/Program.cs#run-host{csharp}

The services start in the order maintenance, relay, receivers, and stop in the reverse order:

1. The receivers stop first. They accept nothing new and wait for deliveries in flight, up to `ShutdownTimeout`. A handler still running after that is cancelled. Its transaction rolls back and the broker redelivers the message.
2. The relay stops next. It finishes the cycle in progress and runs one more, so a message that a handler staged during the drain is still sent. Its leases are released, so another instance takes the shards over at once instead of after the lease time. Each release waits at most 5 seconds, and one that fails or times out is logged (event 105) and skipped: the stop does not throw, and the lease lapses on its own.
3. Maintenance stops last. The [retention](/guide/messaging/retention) loop, when you turn it on, runs with maintenance.

<<< @/../samples/OutboxShop/Program.cs#stop-host{csharp}

The host's own stop token also ends the wait: when the host gives up, the relay and the handlers are cancelled.

When another service of the application fails to start, or the start is cancelled, the generic host disposes its services and does not stop them. Disposing the host then cancels the relay, the receivers and the other loops without the drain above. Messages in flight go back to the broker, and claimed rows are released or lapse with their claim.

### When a process dies

A process that is killed does not drain. Its claimed rows stay claimed and its leases stay held until they expire (30 seconds by default for the relay lease). Another instance then takes over the shard and sends those rows again, with the same message ID, and the consumer's inbox runs the handler once. A test kills a host in the middle of processing and checks that no message is lost and that the handler runs once.

## Health checks

`OutboxRelayHealthCheck`, `MessageStoreHealthCheck` and `ReceiversHealthCheck` are ordinary `IHealthCheck` types. Register them with `AddCheck<T>`, as the sample does for the first two. A failing check never attaches an exception to its result: a driver error can quote a connection string, and a response writer that prints the exception would show it to anyone who can call the endpoint. The store check reports the exception type name in its data and logs the exception (event 350) through the `ILogger<MessageStoreHealthCheck>` it gets from dependency injection; apply your log policy there.

| Check | Unhealthy | Degraded | Healthy |
|---|---|---|---|
| Relay | No cycle has completed yet; the last cycles failed; a shard is blocked by a row the relay cannot prepare; no cycle in the last lease lifetime (stalled) | A shard backs off after a failed send | Otherwise. Holding no lease because another instance holds them is reported as standby |
| Store | A transaction cannot be opened | Not used | A transaction opened and rolled back |
| Receivers | A receiver is being replaced after a fault | Not used | Otherwise |

The relay check reports `shards`, `leases_held`, `shards_backing_off` and `shards_failing` in its data. It does not measure how many messages wait in the outbox or how old the oldest is; the gauges `sinew.outbox.backlog` and `sinew.outbox.oldest_age` do, and they need a store that implements `IOutboxBacklogStore` ([telemetry](/guide/messaging/telemetry)). A relay whose idle poll interval is longer than the lease lifetime is reported as stalled while it is idle.

## Traces and metrics

A message carries the W3C `traceparent` and `tracestate` of the span that staged it in its envelope headers, so one trace follows it from `PublishAsync` to the handler. See [observability](/guide/observability#traces) for the spans and [metrics](/reference/metrics#consumer) for the instruments.

## Limits

- Sagas are not subscribed through the host. Maintenance purges saga tombstones. Outbox, inbox, receipt and quarantine rows are deleted only by [retention](/guide/messaging/retention), which is off until you turn it on.
- The host was run against the in-process transport and fake or in-process broker clients, not against a real broker (Azure Service Bus, Azure Storage Queues and RabbitMQ transports exist; see [transports](/guide/messaging/transports-and-conformance)).
- The host starts one receiver per subscription. A receiver that reports its own death (`IFaultReportingReceiver`) is replaced with backoff; see [Receiver restart](#receiver-restart). A first start that fails still fails the host, because a wrong queue name or credential is a configuration error. A transport whose receiver does not implement the interface is started once and not watched.
- `Subscribe` takes no handler: the handlers are the `IEventHandler<T>` types the generator found. Commands and queries are not delivered through it.
- Access denial of messages the caller may not receive is not built. A message the consumer rejects can be kept with `QuarantineRejected`.
- Native AOT and trimming of the messaging, in-memory, PostgreSQL and Storage Queues packages were checked on the paths listed in [Production hardening](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md#production-hardening). The consumer host and the hosted relay ran under Native AOT in `samples/ShopApi` (in-memory store and transport) and in `samples/MessagingAot` (the PostgreSQL store, and the Storage Queues transport against Azurite).

## Receiver restart

A transport receiver that implements `IFaultReportingReceiver` completes its `Faulted` task when its delivery loop dies on its own. The host then disposes it and creates a new one after 1 s, then 2 s, 4 s, up to a minute, until one starts or the host stops. The wait starts again from the minimum when a replacement ran for `ReceiverHealthyAfter` (a minute) before dying. A stop while a receiver is waiting does not wait for its replacement.

<<< @/../samples/DocSamples/Retention.cs#receiver-restart{csharp}

While a receiver is down its consumer receives nothing, and `ReceiversHealthCheck` is unhealthy. After a restart the check is healthy again; the restarts per consumer are in its data and in `sinew.receiver.restarts`. The delays are `ReceiverRestartMinDelay` (1 s) and `ReceiverRestartMaxDelay` (1 minute) on `MessagingHostOptions`. `sinew.receiver.running` is 1 per consumer while it delivers.

The Azure Storage Queues receiver already retries a failed poll with its own backoff and does not report a fault for it. It reports only a fault it cannot retry, and no test makes it do so: that path is untested. The in-memory receiver does not report faults. Messages in flight when a receiver died are redelivered by the broker when their lease lapses.
