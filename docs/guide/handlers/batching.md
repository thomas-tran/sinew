---
title: Batching
description: "How batch handling relates to ordinary handlers, and where the built batch subscription is documented."
type: concept
area: dispatch
verified: 5457b84
---

# Batching

::: info Status
Built and tested in memory for integration messages, through `IBatchHandler<T>` in `Sinew.Messaging`. Not run against a real broker. There is no batch handler for local commands, queries or events. Decision record: [ADR M13](/adr/M13-batch-processing-and-ordered-consumption).
:::

Handlers in `Sinew` take one message at a time. Batching, where one call receives many messages, exists only for messages that arrive through a transport. This page explains the split and what to do for a local bulk operation.

## Definition

A **batch handler** (`IBatchHandler<T>`) receives a `MessageBatch<T>` holding many messages of one contract and commits their effects, and their inbox records, in one store transaction. See the [glossary](/reference/glossary) for related terms.

## Context

Per-message overhead matters when the work is a bulk write: a search-index update, a warehouse load, a stock adjustment. One round trip for many messages costs less than one round trip for each. The dispatcher does not collect messages over time, so it has nothing to batch. The consumer host does, because it owns the receivers.

## Concepts

### Local handlers are single-message

`ICommandHandler<,>`, `IQueryHandler<,>`, `IStreamQueryHandler<,>` and `IEventHandler<>` each take one message. There are no `[Batch]` or `[Dedupe]` attributes. To apply many changes in one local call, send one command that carries the list and give it a validator that limits the list size. See [validation](/guide/handlers/validation).

### Batch subscriptions are a messaging feature

The generator finds a class that implements `IBatchHandler<T>` and the module registers it; [your own registration is used instead when there is one](/guide/messaging/batch-processing#how-the-handler-is-registered). It is subscribed through the messaging builder. The batch closes at `MaxSize` messages or after `MaxWait`, one tenant at a time. Failure isolation re-runs each message alone when a batch fails. The settings, defaults and failure behaviour are on [batch processing](/guide/messaging/batch-processing).

## Using it

1. Decide whether the messages arrive through a transport. If yes, follow [batch processing](/guide/messaging/batch-processing).
2. If the work is local, model it as one command with a list and a size-limiting validator.

## Behaviour under failure

| Failure | What happens | What you do |
|---|---|---|
| Local bulk command fails | The whole command fails and returns a `DispatchResult` failure or throws | Retry the command; make the handler idempotent |
| Batch subscription handler throws | Isolation re-runs each message alone (default) | See [batch processing](/guide/messaging/batch-processing) |

## Security considerations

A batch holds one tenant's messages and runs as that tenant's workload caller. `[Access]` on the contract is checked once for the batch, before the handler runs, with the same rules as a single delivery of the event. A denial is a handler failure and goes to the failure policy. A local bulk command goes through the same access check as any command: put `[Access]` on it.

## Limits and non-goals

- No local batch handler and no timed collection of local messages.
- A subscription cannot be both a batch subscription and ordered: the host refuses it at start. See [ordered processing](/guide/messaging/ordered-processing).
- One batch handler per contract. Two in a project are [SNW0018](/reference/analyzers#snw0018), because a batch goes to one handler.
- Not verified against a real broker.

## Compare and choose

Use a list-carrying command for a local bulk write you trigger yourself. Use a batch subscription when a transport delivers the messages and you want one transaction per batch.

## Related

- [Batch processing](/guide/messaging/batch-processing)
- [Handlers](/guide/handlers/)
- [ADR M13](/adr/M13-batch-processing-and-ordered-consumption)
