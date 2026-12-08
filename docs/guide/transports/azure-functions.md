---
title: Azure Functions Service Bus trigger
description: Run the Sinew consumer pipeline for a message an Azure Functions Service Bus trigger delivers.
type: guide
area: transports
verified: af13b92
---

# Azure Functions trigger

`Sinew.Transport.AzureFunctions` runs the Sinew consumer pipeline for the message an Azure Functions Service Bus trigger delivers. The Functions host owns the receiver, the scaling and the lock renewal while the function runs. The adapter runs validation, the inbox, the handlers and the failure policy once for that message, then settles the message through the `ServiceBusMessageActions` the trigger provides. It creates no receiver of its own.

::: info Status
Built and tested on net10.0 and net11.0. Verified against a fake `ServiceBusMessageActions`. Not run inside a Functions host or against a real namespace. Isolated worker model only. Native AOT is not claimed. The decisions are in [ADR M12](/adr/M12-azure-service-bus-and-functions) (status: Accepted on 2026-12-07). The queue and topic side is described in [Azure Service Bus](/guide/transports/azure-service-bus).
:::

## Register

Declare the subscription as for any consumer, turn the host's receivers off, and add the adapter. The trigger delivers the messages, so a receiver reading the same entity would compete with it.

<<< @/../samples/DocSamples/ServiceBus.cs#functions-registration{csharp}

The relay can still run in the worker (`RunRelay`), or in another process. A worker that scales to zero does not run a relay between invocations, so staged messages wait for the next one; run the relay where something is always running.

## The function

Pass the consumer name, the message and the actions.

<<< @/../samples/DocSamples/ServiceBus.cs#functions-trigger{csharp}

For managed identity, set the app settings `ServiceBus__fullyQualifiedNamespace` to the namespace host name, and give the function app's identity **Azure Service Bus Data Receiver** on the queue or subscription. No connection string is involved.

**Auto-complete must be off** (`AutoCompleteMessages = false` as above, or `autoCompleteMessages` in host.json). With it on, the host completes the message after the function returns, on top of the settlement made here, and that fails. The adapter cannot see the setting, so it cannot warn you.

## What the adapter does

- **Complete** completes the message.
- **Reject** dead-letters it with the reason, the description and the properties of the settlement decision. The record shows what the consumer recorded.
- **Retry** abandons the message at once. **A retry delay is not honoured:** a trigger invocation has no way to schedule a copy, and Service Bus redelivers an abandoned message immediately. The service's own maximum delivery count dead-letters a message that keeps failing. If you rely on retry delays, a failure policy that backs off is not enough here; use the [transport](/guide/transports/azure-service-bus) with its own receiver, where delays are held or scheduled.
- **Delivery count** is the service's count, so `MaxDeliveryAttempts` works as elsewhere.
- **Duplicates.** The inbox handles a redelivered message once, as on any transport.
- **A lost lock** while settling is logged and counted as `sinew.consumer.lease.lost`; the function does not fail. Any other settlement failure fails the invocation.
- **Cancellation.** When the function's token is cancelled (the host is stopping), nothing is settled. The lock runs out and the message returns.
- **A consumer that throws** leaves the message unsettled and the exception reaches the host, which abandons the message.
- **Deferred** settlement is refused: the invocation ends with the call, so nobody could settle the message later.
- **Hooks** (`OnSucceeded`, `OnFailed`) run inside the call. A hook that needs more time can renew the lock through `IncomingEnvelope.Received.RenewLeaseAsync`. For the handler itself the host renews the lock up to `maxAutoLockRenewalDuration` in host.json.

## Troubleshooting

| Symptom or exact error text | Cause | Fix |
|---|---|---|
| The invocation fails after the message was already settled | Auto-complete is on, so the host completes the message again | Set `AutoCompleteMessages = false` |
| `The adapter was created without subscriptions. Register it with AddSinewServiceBusTrigger() after AddSinewMessaging(...)` | Registration order, or messaging not added | Call `AddSinewServiceBusTrigger()` after `AddSinewMessaging` |
| Messages are handled twice at the same time | The host also runs a receiver on the entity | Set `RunReceivers = false` |

## Limits

- Session-enabled triggers pass `ServiceBusSessionMessageActions`, which the adapter does not accept.
- Batch triggers (an array of messages) are not supported; the adapter takes one message.
- No retry delay, as above.
- Native AOT and trimming are not claimed.
- Not run in a Functions host: the host's behaviour with auto-complete off, and with a function that settles and then returns, is taken from its documentation.

## Related

- [Azure Service Bus](/guide/transports/azure-service-bus)
- [Transports overview](/guide/transports/)
- [ADR M12](/adr/M12-azure-service-bus-and-functions)
