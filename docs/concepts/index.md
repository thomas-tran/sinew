---
title: Concepts
description: The ideas behind Sinew in the order you need them, from the message to the security model, each linked to its concept page.
type: concept
area: introduction
verified: 5457b84
---

# Concepts

::: info Status
Built. Tested on .NET 10 and .NET 11, except where a row says otherwise. Each concept page carries its own status banner with what was verified and what was not. This page is an ordered map. Read the pages in order; each ends with a Next steps section. It does not repeat the concept pages. The glossary decides the names: [glossary](/reference/glossary).
:::

Read the concepts top to bottom the first time. Each one builds on the ones above it; the outbox and relay refer forward to stores and transports, which have their own pages after them. Concepts 1 to 3 are all you need for in-process use. Concepts 4 to 11 are the messaging layer and are opt-in. Concepts 12 and 13 apply to both.

## Definition

A concept page answers "what is this and why does it exist". It does not tell you how to do a task; the [guides](/guide/) do that.

## The order

| # | Concept | In one sentence | Concept page | Also read |
|---|---|---|---|---|
| 1 | Message | An immutable record that asks for work or states a fact, with a kind that decides how it is delivered | [Message, contract and envelope](/concepts/message) | [Messages](/guide/messages), [envelope and contracts](/guide/messaging/envelope-and-contracts) |
| 2 | Handler | The class that does the work for one message type | [Handler](/concepts/handler) | [Handlers](/guide/handlers/) |
| 3 | Dispatcher and pipeline | The service you call, and the fixed stages and middleware a call passes through | [Dispatcher and pipeline](/concepts/dispatcher-and-pipeline) | [Middleware](/guide/handlers/middleware), [events](/guide/handlers/events), [validation](/guide/handlers/validation) |
| 4 | Outbox | Messages saved in your own database in the transaction that changed your data | [Outbox](/concepts/outbox) | [Outbox, inbox and relay](/guide/durability/) |
| 5 | Relay | The worker that sends committed outbox rows to the transport, at least once | [Relay](/concepts/relay) | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| 6 | Inbox | A record, written with the handler's effects, that a message was handled | [Inbox and idempotency](/concepts/inbox-and-idempotency) | [Consumer and inbox](/guide/messaging/consumer-and-inbox) |
| 7 | Idempotency | Making a repeat of the same request or message have the effect of one | [Inbox and idempotency](/concepts/inbox-and-idempotency) | [Idempotent delivery](/guide/durability/idempotency), [quarantine](/guide/durability/quarantine) |
| 8 | Sagas | A process across services with stored state, replies and a timeout | [Sagas](/concepts/sagas) | [Sagas](/guide/sagas), [lightweight sagas](/guide/messaging/lightweight-sagas) |
| 9 | Ordering and batching | Processing messages with the same key in order, and many messages in one transaction | [Ordering and batching](/concepts/ordering-and-batching) | [Ordered processing](/guide/messaging/ordered-processing), [batch processing](/guide/messaging/batch-processing) |
| 10 | Transports | The plug-in boundary to a broker | [Transports](/concepts/transports) | [Choosing a transport](/guide/transports/) |
| 11 | Stores | The database component that commits outbox, inbox and quarantine with your data | [Stores](/concepts/stores) | [Choosing a store](/guide/stores/), [store contract](/guide/stores/message-store) |
| 12 | Multi-tenancy | Carrying a tenant on every call and message | [Multi-tenancy](/concepts/multi-tenancy) | [Multi-tenancy](/guide/multi-tenancy) |
| 13 | Security model | Caller kinds, access rules, encryption and the manifest | [Security model](/concepts/security-model) | [Access](/guide/security/access), [manifest](/guide/security/manifest), [encryption](/guide/security/encryption) |

Each concept page has the same sections: definition, context, concepts, how it works, using it, configuration, behaviour under failure, security considerations, limits, operations, compare and choose, related and next steps. The guides in the last column give the task steps.

## How the concepts fit

1. A **message** is sent to the **dispatcher**, which runs the **pipeline** and calls one **handler**.
2. If the message is an integration event, the dispatcher writes it to the **outbox**. A **relay** sends it through a **transport**.
3. On the other side a consumer handles it with an **inbox** check, in one **store** transaction, so a duplicate does nothing twice.
4. A **saga** reacts to several such messages and decides an outcome. **Ordering** and **batching** change how a consumer takes messages from the transport.
5. **Multi-tenancy** and the **security model** apply to every step.

See the [architecture overview](/architecture) for a picture of the parts.

## Using it

Read the concept first, then do the matching [tutorial](/tutorials/): tutorial 1 covers concepts 1 to 3, tutorial 2 adds the pipeline, tutorial 3 covers 4 and 5, tutorial 4 covers 6 and 7, tutorial 5 covers 8, and tutorial 6 covers 10. Tutorial 3 also uses a store (11).

## Limits and non-goals

Not built, and therefore not concepts you can use yet: rate limiting, an after-commit hook, `PublishToTopicAsync`, request/reply, claim check, cells and regions. Pages that describe them, such as [scale tiers](/guide/hyperscale/scale-tiers), are marked "not built" in the sidebar.

## Related

- [Learning path](/introduction/learning-path)
- [Glossary](/reference/glossary)
- [Technical design](/design/)
