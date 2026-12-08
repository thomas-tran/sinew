---
title: Concepts
description: The ideas behind Sinew in the order you need them, from the message to the security model, each linked to its concept page.
type: concept
area: introduction
verified: 20cad23
---

# Concepts

::: info Status
Built. Tested on .NET 10 and .NET 11, except where a row says otherwise. Each concept page carries its own status banner with what was verified and what was not. This page is an ordered map. It does not repeat the concept pages. The glossary decides the names: [glossary](/reference/glossary).
:::

Read the concepts top to bottom the first time. Each one depends only on the ones above it. Concepts 1 to 3 are all you need for in-process use. Concepts 4 to 9 are the messaging layer and are opt-in.

## Definition

A concept page answers "what is this and why does it exist". It does not tell you how to do a task; the [guides](/guide/) do that.

## The order

| # | Concept | In one sentence | Read |
|---|---|---|---|
| 1 | Message | An immutable record that asks for work or states a fact, with a kind that decides how it is delivered | [Messages](/guide/messages), [envelope and contracts](/guide/messaging/envelope-and-contracts) |
| 2 | Handler | The class that does the work for one message type | [Handlers](/guide/handlers/) |
| 3 | Dispatcher and pipeline | The service you call, and the fixed stages and middleware a call passes through | [Handlers](/guide/handlers/), [middleware](/guide/handlers/middleware), [events](/guide/handlers/events), [error handling](/guide/handlers/error-handling), [validation](/guide/handlers/validation) |
| 4 | Outbox | Messages saved in your own database in the transaction that changed your data | [Outbox, inbox and relay](/guide/durability/) |
| 5 | Relay | The worker that sends committed outbox rows to the transport, at least once | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| 6 | Inbox | A record, written with the handler's effects, that a message was handled | [Consumer and inbox](/guide/messaging/consumer-and-inbox) |
| 7 | Idempotency | Making a repeat of the same request or message have the effect of one | [Idempotent delivery](/guide/durability/idempotency), [quarantine](/guide/durability/quarantine) |
| 8 | Sagas | A process across services with stored state, replies and a timeout | [Sagas](/guide/sagas), [lightweight sagas](/guide/messaging/lightweight-sagas) |
| 9 | Ordering and batching | Processing messages with the same key in order, and many messages in one transaction | [Ordered processing](/guide/messaging/ordered-processing), [batch processing](/guide/messaging/batch-processing), [handler batching](/guide/handlers/batching) |
| 10 | Transports | The plug-in boundary to a broker | [Choosing a transport](/guide/transports/), [transports and conformance](/guide/messaging/transports-and-conformance) |
| 11 | Stores | The database component that commits outbox, inbox and quarantine with your data | [Choosing a store](/guide/stores/), [store contract](/guide/stores/message-store) |
| 12 | Multi-tenancy | Carrying a tenant on every call and message | [Multi-tenancy](/guide/multi-tenancy) |
| 13 | Security model | Caller kinds, access rules, the manifest and message encryption | [Access](/guide/security/access), [manifest](/guide/security/manifest), [encryption](/guide/security/encryption) |

The pages in the table are the concept pages today. Some are of type guide because they also give the steps. Where a concept page is missing a section of the [concept structure](https://github.com/thomas-tran/sinew/blob/develop/docs/_authoring/STYLE.md), that is a known gap, not an omission on purpose.

## How the concepts fit

1. A **message** is sent to the **dispatcher**, which runs the **pipeline** and calls one **handler**.
2. If the message is an integration event, the dispatcher writes it to the **outbox**. A **relay** sends it through a **transport**.
3. On the other side a consumer handles it with an **inbox** check, in one **store** transaction, so a duplicate does nothing twice.
4. A **saga** reacts to several such messages and decides an outcome. **Ordering** and **batching** change how a consumer takes messages from the transport.
5. **Multi-tenancy** and the **security model** apply to every step.

See the [architecture overview](/architecture) for a picture of the parts.

## Using it

Learn each concept by doing the matching [tutorial](/tutorials/): tutorial 1 covers 1 to 3, tutorial 3 covers 4 and 5, tutorial 4 covers 6 and 7, tutorial 5 covers 8, and tutorial 6 covers 10 and 11.

## Limits and non-goals

Not built, and therefore not concepts you can use yet: rate limiting, an after-commit hook, `PublishToTopicAsync`, request/reply, claim check, cells and regions. They are on the [roadmap](/guide/hyperscale/scale-tiers) pages and marked "not built" in the sidebar.

## Related

- [Learning path](/introduction/learning-path)
- [Glossary](/reference/glossary)
- [Technical design](/design/)
