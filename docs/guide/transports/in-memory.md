---
title: In-memory transport
description: The in-process transport for tests and local runs, what it declares, what it refuses and what it records for assertions.
type: guide
area: transports
verified: 5457b84
---

# In-memory transport

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the transport conformance kit (CK-T01 to CK-T06) and the tests of `Sinew.Transport.InMemory.Tests`. Not verified: behaviour under load. There is no durable local transport.
:::

The in-memory transport is a broker inside one process. Each destination is a queue, receivers of one source compete for its messages, and nothing survives the process. Use it in tests, in samples and on a developer machine when no broker is running. Do not use it to move messages between processes.

## Prerequisites

- Package `Sinew.Transport.InMemory` and `Sinew.Messaging`.
- A message store. The outbox still needs one; the samples pair this transport with the in-memory store or PostgreSQL ([`samples/OutboxShop`](https://github.com/thomas-tran/sinew/tree/develop/samples/OutboxShop), [`samples/EfCoreShop`](https://github.com/thomas-tran/sinew/tree/develop/samples/EfCoreShop)).

## Steps

1. Call `UseInMemoryTransport()` on the messaging builder inside `AddSinewMessaging`. The only parameter is the transport name, default `memory`. It makes one broker for that service provider. When several service providers in one process must reach each other, create an `InMemoryTransport` and give it to each with `UseSharedInMemoryTransport(transport)`.
2. Declare contracts and subscriptions as for any transport. The transport maps a destination name to a queue of the same name.
3. Resolve `InMemoryTransport` (also registered as `ITransport`) to subscribe or to read what it recorded.

`InMemoryTransportOptions.MaxMessageBytes` (default 1 MiB) is an argument of the public constructor `new InMemoryTransport(name, timeProvider, options)`; `UseInMemoryTransport` does not take options, so register such a transport with `UseSharedInMemoryTransport`.

## What it declares

| Capability | Value |
|---|---|
| Settlement | Per message |
| Ordering | `SingleActiveConsumer`; per-key order across competing consumers is not declared |
| Native deduplication | No |
| Native delayed delivery | No (a retry delay is honoured through the supplied `TimeProvider`) |
| Native dead letter | No (rejected messages are kept in `Rejected`) |
| Lease renewal | No |
| Message size | `MaxMessageBytes`, default 1 MiB. A larger payload fails the send with an `ArgumentException` that names the size |
| Broker-side filtering | No |

## What it refuses

| Configuration | Result |
|---|---|
| Topic patterns on a subscription | `NotSupportedException`: the in-memory transport has no topics |
| A consumer mode other than competing | `NotSupportedException` |
| A second receiver on a queue that an ordered subscription holds, or an ordered subscription on a queue that has a receiver | `InvalidOperationException`: competing receivers would split an ordering key |
| `MaxInFlight` below 1 | `ArgumentOutOfRangeException` |

## Testing with it

- `InMemoryTransport.WaitForSettlementAsync(match, timeout, ct)` waits until a receiver has settled a message that `match` accepts ([testing messaging](/guide/testing#testing-messaging)).
- `InMemoryTransport.Settlements` lists every settlement applied, with source queue, kind, delay, reason, description and properties.
- `InMemoryTransport.Rejected` lists refused messages with headers, payload and reason.
- A retry delay uses the `TimeProvider` passed in, so a test that advances a fake clock controls redelivery.
- When a sink throws for a message of an ordered subscription, the receiver takes nothing new until every delivery in flight has returned, so queued messages come back in their original order.

`TestHost` in `Sinew.Testing` runs local dispatch and, when asked, the consumer host; see [Testing](/guide/testing) for what it covers.

## Troubleshooting

| Symptom or exact error text | Cause | Fix |
|---|---|---|
| `An ordered subscription of the in-memory transport needs the queue to itself` | Two receivers on one queue, one of them ordered | Use one receiver, or a broker adapter with sessions |
| `The in-memory transport has no topics. Leave TopicPatterns empty and filter in the consumer.` | A subscription with topic patterns | Remove the patterns |
| `... the in-memory transport accepts at most 1048576. Use a claim check for larger payloads (UseClaimCheck).` | Payload over the limit | Shrink the payload, register a [claim check](/guide/durability/claim-check) store or raise the option through the constructor |

## Limits

| Limit | Value |
|---|---|
| Scope | One process; messages are lost when it ends |
| Message size | 1 MiB by default |
| Topics, broadcast, native delay, dead-letter queue | None |

## Next steps

- [Transports overview](/guide/transports/)
- [Azure Storage Queues](/guide/transports/azure-storage-queues)
- [Transport SPI design](/design/transport-spi)
