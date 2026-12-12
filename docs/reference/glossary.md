---
title: Glossary
description: One-sentence definitions of the terms Sinew documentation uses, each linked to the page that explains it.
type: reference
area: messaging
verified: 5457b84
---

# Glossary

::: info Status
Each definition was checked against the code under `src/` and the guide or design page named in the last column. Terms marked "Not built" describe a design that has no code yet (see [stages](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md)). Public API names are left out of the definitions on purpose; the linked pages carry them.
:::

The glossary decides the name for each concept. Use the term in the first column on every page, and link to this page where you define it. Add a row, in alphabetical order, in the same change that introduces a term.

| Term | Definition | Read more |
|---|---|---|
| Admission | The pipeline stage that refuses a dispatch past the nesting depth limit or after the caller's deadline. Concurrency limits and priority shedding are not built. | [Admission and overload](/guide/hyperscale/admission) |
| At least once | The delivery guarantee of the durable path: a message is not lost once its transaction commits, but it can arrive more than once, so consumers remove duplicates. | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| Behavior | Code that runs around many handlers, for example timing or caching, as one step of the dispatch pipeline. | [Middleware](/guide/handlers/middleware) |
| Binding | A way a route is reached from outside the process: an HTTP endpoint or a transport destination. Recording bindings in the manifest is not built, and neither are MCP tool bindings. | [Access and caller identity](/guide/security/access) |
| Business key | A message property marked with `[BusinessKey]` (for example the order number) that travels in the envelope and shows in logs and the quarantine listing, so you can find the messages of one business object. | [Messages](/guide/messages) |
| Caller context | Who is making a call (user, service, workload, system, agent or device), with tenant and deadline, set by the entry adapter before dispatch. | [Access and caller identity](/guide/security/access) |
| Capability | Something a broker does natively, such as ordering, delay or dedupe, that a transport adapter declares so the framework covers only what is missing. | [Transports and conformance](/guide/messaging/transports-and-conformance) |
| Cell | A full copy of a service stack (instances, database, broker) that serves a slice of customers, so a failure stays inside that slice. Not built. | [Cells and regions](/guide/hyperscale/cells-and-regions) |
| Claim check | Storing a large message body in blob storage and sending a small envelope that carries a reference to it. Not built; only the pointer property of the interop profile exists. | [Claim check](/guide/durability/claim-check) |
| Consumer | The component that receives envelopes from a transport, validates and decodes them, removes duplicates, runs the handler in one store transaction and tells the transport how to settle the message. | [Consumer and inbox](/guide/messaging/consumer-and-inbox) |
| Contract | The registration that ties a message type to a wire name, a version, a codec and a destination, so it may cross a process boundary. | [Messages](/guide/messages) |
| Destination | The logical name a contract is sent to, which with one transport per service is also the queue or topic name. | [Routing](/guide/messaging/routing) |
| Direct publish | Sending a message straight to the broker without an outbox, so it is not atomic with any database write. | [Direct publish](/guide/messaging/direct-publish) |
| Dispatcher | The service you call to send a command or query, publish an event or stream a result to its handler. | [Handlers](/guide/handlers/) |
| Envelope | The metadata that travels with a payload (message ID, type, time, correlation, causation, tenant and more, as CloudEvents 1.0 attributes plus Sinew extensions); the payload bytes are encoded once and sent unchanged. | [Envelope and contracts](/guide/messaging/envelope-and-contracts) |
| Fencing token | A number that grows each time a lease is acquired and travels with every state change, so a holder that lost its lease cannot update rows the new holder owns. | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| Handler | The class that does the work for one kind of message. | [Handlers](/guide/handlers/) |
| Inbox | The record a consumer writes, in the same transaction as the handler's effects, that a message was processed, so a redelivered message does not repeat the effects. | [Consumer and inbox](/guide/messaging/consumer-and-inbox) |
| Integration event | An event that other services react to; it leaves the process through the outbox and needs a stable wire name. | [Messages](/guide/messages) |
| Lane | Inside a consumer, the queue for one active ordering key: its messages run one at a time in order while other lanes run in parallel, and a lane exists only while a message of its key is running or waiting. | [Ordered processing](/guide/messaging/ordered-processing) |
| Lease | A time-limited claim that one instance holds on a relay shard, so other instances skip that shard until the lease expires or is released. | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| Manifest | The list of routes of a service with their kind, access level, caller kinds, policy and pipeline stages, diffed in CI to catch accidental exposure. Schemas and bindings are not built. | [Manifest and CI gate](/guide/security/manifest) |
| Message | An immutable record that asks for work (a command or query) or states a fact (an event); its interface decides how it is delivered. | [Messages](/guide/messages) |
| Message store | The database component that commits outbox rows, dedupe records, leases and quarantine entries atomically with your business data. | [Store contract and in-memory](/guide/stores/message-store) |
| Ordering key | The value of a message property (for example the order ID) that names the sequence a message belongs to; messages with the same key are processed in order and messages with different keys in parallel. | [Ordered processing](/guide/messaging/ordered-processing) |
| Outbox | Messages written to the service's own database in the same transaction as the business data, so they are sent only if that transaction commits. | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| Quarantine | The place in the message store for a message that cannot be processed and will not succeed on retry, kept with a reason code until an operator replays or discards it. | [Quarantine](/guide/durability/quarantine) |
| Receipt | A stored record that a keyed operation ran and what it returned, so a repeat with the same key and request gets the stored result and does not run the work again. | [Idempotency receipts](/guide/durability/idempotency-receipts) |
| Relay | The worker that claims committed outbox rows, shard by shard under a lease, and sends them to the transport at least once. | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| Remote command | A command with a stable wire name and no handler in the current service, staged in the outbox for the service that owns it. Not built; publish an event the other service handles instead. | [Messages](/guide/messages) |
| Replay | Running a quarantined message again through the consumer that rejected it, with its dedupe record kept. | [Quarantine](/guide/durability/quarantine) |
| Route | One message type and its handler, with an ID and an access level. It is not an ASP.NET Core route. | [Access and caller identity](/guide/security/access) |
| Saga | A process across services that reacts to events, sends commands and compensates when a step fails, with its state stored under a version. | [Sagas](/guide/sagas) |
| Scale tier | A named set of defaults for the durable path (relay mode, dedupe strategy, shard count, admission, tracing sample) chosen per service. Not built. | [Scale tiers](/guide/hyperscale/scale-tiers) |
| Shard | A slice of the outbox chosen by a stable hash of tenant and ordering key (or of the message ID when there is no key), so the rows of one key are sent in commit order by one relay at a time. | [Outbox and relay](/guide/messaging/outbox-and-relay) |
| Transport | The plug-in boundary between Sinew and a broker: an adapter that sends and receives envelopes and declares what the broker does natively, while Sinew supplies the guarantees the broker lacks. | [Transports and conformance](/guide/messaging/transports-and-conformance) |
| Wire name | The stable text name and version given by `[Message]` that identifies a contract on the wire, so the C# type can be renamed or moved. | [Messages](/guide/messages) |
| Wire profile | The rule set that decides how a message looks on a broker: which headers or properties carry the message ID and type, and whether the body is CloudEvents. | [Wire profiles and interop](/guide/messaging/wire-profiles-and-interop) |
