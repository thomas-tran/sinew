---
title: Message, contract and envelope
description: What a Sinew message is, how a contract gives it a stable wire identity, and what the envelope carries when a message leaves the process.
type: concept
area: dispatch
verified: 5457b84
---

# Message, contract and envelope

::: info Status
Built. Tested on .NET 10 and .NET 11: the five message kinds, `[Message]`, `[BusinessKey]`, contract registration with System.Text.Json source generation, the CloudEvents envelope and the receiver checks. Verified against: the in-memory transport, PostgreSQL 17.6 and golden files. Not verified: a real broker. Not built: remote commands through `SendAsync`, upcasting between contract versions, payload signing, a binary envelope, the `[OrderingKey]` attribute. Decision records: [ADR M8](/adr/M8-string-identity-and-wire-profiles), [ADR M1](/adr/M1-dispatcher-to-outbox).
:::

A message is a C# record that asks for work or states a fact. Every use case in Sinew starts with one. You need this concept first: the dispatcher, the outbox and every transport work on messages.

## Definition

A **message** is an immutable record that implements one of the message interfaces, all derived from `IMessage`. A **contract** is the registration that ties a message type to a wire name, a version, a codec and a destination. An **envelope** is the set of attributes (identity, time, tenant, correlation) that travels next to the payload when a message crosses a process boundary. See the [glossary](/reference/glossary).

## Context

Inside one process a message is routed by its CLR type and needs no name. Once it goes through a transport, the type name must not be its identity, or you could not rename or move the record. A contract gives it a stable name and version. The receiver finds the type from that name and version and never from a type name on the wire, so a hostile payload cannot make it create a type you did not register. Without contracts, every rename would break a consumer and every payload would be a deserialization risk.

## Concepts

### The five kinds

| Kind | Interface | Result | Handlers | Crosses the process |
|---|---|---|---|---|
| Command | `ICommand` or `ICommand<TResult>` | None, or one value | Exactly one | No |
| Query | `IQuery<TResult>` | One value | Exactly one | No |
| Event | `IEvent` | None | Zero or more | No |
| Integration event | `IIntegrationEvent` | None | Zero or more, in any service | Yes, through the outbox |
| Stream query | `IStreamQuery<TItem>` | A sequence | Exactly one | No |

<<< @/../samples/DocSamples/MessagesPage.cs#kinds{csharp}

### Wire name and version

An integration event carries `[Message(name, Version = n)]`. The name is lower case letters and digits separated by `.`, `-` or `_`, for example `orders.order-placed`. The version is at least 1 and is never part of the name. A wire name and version identify one contract, and a CLR type has one contract.

<<< @/../samples/DocSamples/MessagesPage.cs#integration-event{csharp}

### Business key

`[BusinessKey]` on a property marks the value people search by, such as the order number. It travels in the envelope and appears on spans and in logs, so never use personal data as a business key.

### The envelope

The default profile follows CloudEvents 1.0. The attributes that matter first are `id` (text of 1 to 128 characters, a UUIDv7 unless you supply one, unchanged when the relay resends), `type` and `dataschema` (the wire name and `urn:sinew:contract:{name}:{version}`), `time`, `correlationid`, `causationid`, `tenant`, `orderingkey` and `sinewenvversion` (the envelope format version, 1 for plaintext and 2 for an encrypted payload). The payload is encoded once, when the message is staged, and the relay sends those exact bytes.

## How it works

1. You register each message a service sends or receives with `AddContract<T>`. Registering the same name and version, or the same type, twice throws at startup.
2. When a message is staged, the serializer encodes the payload once, builds the envelope and computes a hash of the payload for duplicate detection.
3. A receiver checks the envelope in a fixed order and returns the first failure as a reason code, never as an exception: `InvalidEnvelope`, `Oversize`, `UnknownContract`, `UnsupportedContentType`, `Expired`, `DecodeFailed`.
4. Only a message that passes every check reaches a handler.

The order of a message through a service is shown below. Every message in it, from `OrderPlaced` to `NotificationRequested`, is an integration event with its own contract.

![Sequence of the Aspire shop order flow: the order API commits an order and stages OrderPlaced, and the notifications and inventory services exchange stock and status messages through queues, each step committing in its own database.](/diagrams/09b-aspire-shop-order-sequence.svg)

<DiagramInteractive name="09b-aspire-shop-order-sequence" />

### Reading the diagram

Participants are the shopper, the three services and their databases and the queue. Read the arrows top to bottom. A solid arrow into a database is a transaction that commits; an arrow between services is a message, delivered at least once. The point to take away: each service commits its own database change and the staged message in one transaction, and every hop is a message with a contract.

| Step | Who | What is committed | What can fail here |
|---|---|---|---|
| 1 to 4 | order-api | Receipt, order row and staged `OrderPlaced` | A rollback leaves nothing staged |
| 5 to 7 | relay, notifications | Inbox row and saga state with the staged requests | A crash before the mark resends with the same ID |
| 8 to 11 | inventory | Inbox row, stock change and the staged answer | A rejected message goes to quarantine |
| 12 to 19 | order-api, notifications | Status change, notification batch | Duplicates stop at the inbox |

## Using it

Declare the record, give an integration event a wire name, and register it. The registration includes the codec, which is source generated, so nothing is discovered by reflection.

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs#register-contracts{csharp}

To publish it, see [publishing integration events](/guide/messaging/publishing-integration-events). To change a contract in an incompatible way, register a new version next to the old one. A reader that has not registered the new version rejects it as `UnknownContract`.

## Configuration

| Option | Default | Valid range | Effect |
|---|---|---|---|
| `MessageSerializerOptions.MaxPayloadBytes` | 1 MiB | positive | Larger payloads are refused as `Oversize` |
| `MessageSerializerOptions.ServiceName` | entry assembly name | text | Becomes the envelope `source`, `/services/{name}` |
| `MessageSerializerOptions.KeyProvider` | none | an `IMessageKeyProvider` | Required when a contract is encrypted: `[Encrypted]` on the type or `encrypt: true` |
| `[Message]` `Version` | 1 | 1 or more | Part of the contract identity |

The full list is in the [configuration reference](/reference/configuration).

## Behaviour under failure

| Failure | What the framework does | Guarantee | What you see | What you do |
|---|---|---|---|---|
| Two contracts claim one name and version | Throws at startup | None sent | `InvalidOperationException` naming the contract | Rename or bump the version |
| Message ID longer than 128 characters | Refuses at staging | Nothing staged | An exception at `StageAsync` | Shorten the supplied ID |
| Unknown contract arrives | Rejects before deserialization | Handler never runs | `sinew.quarantine.added` with reason `UnknownContract`, when quarantine is on | Deploy readers first, then replay |
| Payload over the limit | Rejects | Handler never runs | Reason `Oversize` | Send a smaller payload, or raise `MaxPayloadBytes` |
| Payload cannot be decoded | Rejects | Handler never runs | Reason `DecodeFailed` | Fix the producer or add a version |

## Security considerations

A receiver parses only types you registered, so a payload cannot select its own type. The envelope is plaintext metadata: the tenant, correlation ID and business key are readable on the broker. `[Encrypted]` on the type, or `encrypt: true` on the registration, encrypts only the payload. See the [security model](/concepts/security-model).

## Limits and non-goals

Remote commands (a command with a wire name and no local handler, staged by `SendAsync`) are not built; publish an event the other service handles. Upcasters, a binary envelope, and payload signing are not built. A payload that is larger than the transport allows needs a [claim check](/guide/durability/claim-check); see [transports](/concepts/transports).

## Operations

Watch `sinew.quarantine.added` by `sinew.reason` for contract and size rejections, and `sinew.dispatch.duration` for local dispatch. Names and tags are in the [metrics reference](/reference/metrics).

## Compare and choose

| You want to | Use |
|---|---|
| Read data | `IQuery<T>` |
| Change state in this service | `ICommand` or `ICommand<T>` |
| Let other parts of this service react | `IEvent` |
| Tell other services something happened | `IIntegrationEvent` with `[Message]` |

Do not publish a request and wait for a reply, and do not send a command for a fact. Publish the fact and let the other side decide.

## Related

- [Messages guide](/guide/messages) and [envelope and contracts guide](/guide/messaging/envelope-and-contracts)
- [Envelope and codecs design](/design/envelope-and-codecs)
- [Glossary](/reference/glossary)
- [ADR M8](/adr/M8-string-identity-and-wire-profiles)

## Next steps

Read [handler](/concepts/handler) next. To build with messages, start the [first tutorial](/introduction/getting-started).
