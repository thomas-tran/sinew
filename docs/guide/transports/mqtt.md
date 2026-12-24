---
title: MQTT
description: Receive MQTT device messages in a Sinew consumer through RabbitMQ's MQTT plugin, and why there is no MQTT transport.
type: guide
area: transports
verified: 4aedf00
---

# MQTT

There is no MQTT transport. A broker that speaks MQTT to devices and a queue protocol to services does the job: devices publish to the broker, the broker puts the messages in a queue, and Sinew reads the queue with a transport it has.

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: a RabbitMQ 4.1.8 container with its MQTT plugin and an MQTT 5 client, from the publish to the handler, with a retry, a duplicate and a rejected message. Not verified: Azure Event Grid as the bridge, MQTT 3.1.1 clients, TLS, topic permissions, a cluster, and throughput. Not built: an MQTT transport package, sending to devices, and a `Device` caller.
:::

## Definition

A **bridge** is a broker that accepts MQTT and hands the messages to a queue. The [transport](/reference/glossary) then only sees the queue.

## Context

A Sinew consumer needs a broker that can redeliver a message later, reject it, and tell how often it was delivered. MQTT brokers resend an unacknowledged message only when the client reconnects, so an MQTT transport would have to build retries and dead letters itself. A queue has them. The decision and what would change it are in [ADR M17](/adr/M17-rabbitmq-transport#addendum-2026-12-24-the-routing-key-and-mqtt).

## How it works

1. A device publishes to `devices/pump-7/temperature`.
2. The MQTT plugin publishes the message to the topic exchange `amq.topic`, with the routing key `devices.pump-7.temperature`. MQTT 5 user properties become headers.
3. A binding puts it in the consumer's queue.
4. The RabbitMQ transport delivers it. `IncomingEnvelope.NativeRoutingKey` holds the routing key, also after a retry and in a quarantined message.
5. A [wire profile](/guide/messaging/wire-profiles-and-interop) turns the topic and the headers into an envelope, and the consumer validates, deduplicates and handles it like any other message.

## Using it

### 1. Describe the message

<<< @/../tests/Sinew.Transport.RabbitMq.Tests/RabbitMqMqttBridgeTests.cs#contract{csharp}

### 2. Read the device's format

A device does not send CloudEvents headers, so the default profile rejects its messages. Write a profile that says where the ID, the device and the contract are:

<<< @/../tests/Sinew.Transport.RabbitMq.Tests/RabbitMqMqttBridgeTests.cs#profile{csharp}

The device must send an ID that is the same when it publishes the same reading again. Without one there is nothing to deduplicate on, and this profile rejects the message as `InvalidEnvelope`. Do not use a hash of the payload: two equal readings would count as one.

### 3. Register it

<<< @/../tests/Sinew.Transport.RabbitMq.Tests/RabbitMqMqttBridgeTests.cs#register{csharp}

### 4. Bind the queue

The transport creates the queue but not this binding. Create it in your broker's deployment, or once with the RabbitMQ client:

<<< @/../tests/Sinew.Transport.RabbitMq.Tests/RabbitMqMqttBridgeTests.cs#bind{csharp}

Use `devices.*.temperature` for every device. Bind before devices publish: the exchange drops a message that no queue is bound for.

### 5. Handle it

<<< @/../tests/Sinew.Transport.RabbitMq.Tests/RabbitMqMqttBridgeTests.cs#handle{csharp}

## Azure Event Grid

Not tested. Event Grid's MQTT broker can [route messages to a custom topic](https://learn.microsoft.com/en-us/azure/event-grid/mqtt-routing), and a custom topic can deliver to a Service Bus queue that the [Service Bus transport](/guide/transports/azure-service-bus) reads. Expect to write a wire profile for the event format, and check the order: Event Grid does not guarantee it.

## Behaviour under failure

| Failure | What happens | What you do |
|---|---|---|
| The handler fails | The message waits in a retry queue and comes back with the same topic | Nothing |
| The device publishes again after a lost acknowledgement | The inbox drops the duplicate, because the ID is the same | Nothing |
| The topic or the ID is not what the profile expects | Rejected as `InvalidEnvelope`, in `<queue>.dead` with its topic in `sinew.origin-routing-key` | Fix the device or the profile |
| A topic level contains a dot | The plugin uses dots between levels, so `pump.7` reads as two levels and this profile rejects it | Do not use dots in topic levels |
| The device publishes with QoS 0 | The message can be lost before the broker has it | Publish with QoS 1 |

## Security considerations

- **The topic is as trustworthy as the broker's rules.** A profile that reads the device from the topic believes it. Give each device its own credentials and allow it to publish only to its own topics, with RabbitMQ's [topic permissions](https://www.rabbitmq.com/docs/access-control).
- **User properties are the device's own claims.** Never take the device, the tenant or a right from one. A device cannot replace its topic through a user property: the transport ignores `sinew.origin-routing-key` on a message that did not come from its own retry queue, and overwrites it on every copy.
- **The handler runs as a workload.** Sinew sees the consumer's identity, not the device's. `CallerKind.Device` exists, but nothing sets it. Check in the handler what a device may do.
- Put the device in the message ID, as the profile above does. Otherwise a device can use the ID of another one and make the inbox drop its message.

## Limits and non-goals

- **Business events, not raw telemetry.** Every message costs a store transaction. Aggregate a fast stream before it reaches a consumer.
- **Receive only.** The transport sends to queues and fan-out exchanges, not to `amq.topic`, so it cannot publish to a device's topic.
- One transport per host. A service that uses Service Bus for its other messages needs a second host for the bridge.

## Related

- [RabbitMQ transport](/guide/transports/rabbitmq)
- [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop)
- [Transports overview](/guide/transports/)
