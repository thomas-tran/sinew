---
title: Batch processing
description: "Batch subscriptions: one handler call for many messages of one contract, committed together."
type: guide
area: messaging
verified: 5457b84
---

# Batch processing

A batch subscription hands your handler many messages of one contract in one call, and commits their effects together. Use it when the cost is per call, not per message: a bulk insert, a search-index update, a warehouse load.

::: info Status
Built and tested in memory (unit, host and property tests). Not run against a real broker. Registration by the generated module is in the source and not yet in a release: in 1.0.0 you register the handler yourself. Decisions: [ADR M13](/adr/M13-batch-processing-and-ordered-consumption), accepted on 2026-12-07. Not built: a way to reject one item of a batch from the handler, combining batches with [ordered processing](/guide/messaging/ordered-processing), and per-message spans.
:::

## Write the handler

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/BatchOrderingSamples.cs#batch-handler{csharp}

Each item has the message and its `ConsumeContext`. `batch.Transaction` is the store transaction of the whole batch. A batch handler needs a message store; with `UseMessageStore` off, `Transaction` throws and staging fails with an explanatory error.

## Subscribe

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/BatchOrderingSamples.cs#subscribe-batch{csharp}

| Setting | Meaning |
|---|---|
| `MaxSize` | The most messages in a batch. Default 100 |
| `MaxWait` | The longest a message waits for its batch to fill, counted from the first message. Default 1 second |
| `MaxConcurrentBatches` | Batches running at once. Default 1 |
| `IsolateFailures` | What a failing batch does. Default `true` |
| `LeaseRenewInterval` | How often held messages have their lease extended. Default 10 seconds |

A batch closes when it reaches `MaxSize` or when `MaxWait` has passed, whichever comes first. A batch holds one tenant's messages, because a handler runs as one tenant's workload caller. `[Access]` on the contract is checked once per batch, as for a single delivery; a denial goes to the failure policy. Other contracts sent to the same destination are rejected as having no handler, so give a batch subscription its own destination.

## How the handler is registered

The source generator finds the class and the `Add{Module}Module()` of its project registers it, as it does an event handler. The handler is scoped unless it has [`[HandlerLifetime]`](/guide/handlers/#choosing-a-handler-lifetime): a new instance for every batch. A project whose only Sinew type is a batch handler gets a module too.

You can register the handler yourself, for example to build it with a factory:

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/BatchOrderingSamples.cs#register-batch-handler{csharp}

| Situation | What the subscription calls |
|---|---|
| You register `IBatchHandler<T>` | Your registration, with its lifetime, in whatever order you call the module |
| You do not | The handler that the module registers |
| Two handlers for one contract in one project | The build fails with [SNW0018](/reference/analyzers#snw0018), unless that project registers one itself |
| Two modules each bring a handler | The host does not start, and the error names both. Register the one to use |
| No handler | The host does not start |

The generator leaves out a class that generated code cannot create: a private, protected or file-local class, a generic class, a class nested in a generic type, and a struct. Nothing is reported for it. Register such a handler yourself.

**Coming from 1.0.0.** Keep your registration or delete it; both work. While it is there, it is the one that is used, and `[HandlerLifetime]` on the class has no effect on it.

## What commits, and what is settled

The batch is the unit of work. One store transaction holds the inbox record of every message, whatever the handler writes, and every message the handler stages. They commit together or not at all. Settlement is per message: each message is completed, retried or rejected on its own, so the transport needs no batch support.

- **Duplicates.** A message the inbox has seen is completed without reaching the handler. The others run.
- **Failure with isolation (default).** If the handler throws or the commit fails, the transaction rolls back, and each message is run again alone, in its own transaction. Messages that succeed alone commit. The one that fails goes to the failure policy: retry or reject. The cost is that a failing batch of N runs the handler up to N + 1 times.
- **Failure without isolation.** Every message of the batch gets the same failure and nothing commits.
- **A batch of one** is its own isolation: it commits or fails as a unit.
- **`RejectMessageException`** rejects the message only when the handler ran for one message. In a larger batch it cannot say which item, so it is treated as a failure and isolated.
- **Lifecycle hooks and failure policy.** `OnSucceeded` and `OnFailed` run once per message, after the commit and before settlement, as for a single message. A hook that throws affects only that message. Quarantine, if on, applies per rejected message.

Messages are written to the inbox in message-ID order, so two batches that share messages lock in the same order and do not deadlock each other.

## Lease renewal and size limits

The sink asks the transport to extend the lease of every held message, from when it arrives until its batch is settled, every `LeaseRenewInterval`. Keep it well below the broker's lock duration. Renewals are sent one after another, so a very large batch with a slow broker may renew slowly.

The receiver holds `MaxSize` times `MaxConcurrentBatches` messages unsettled at once. A transport that has a limit declares it as `TransportCapabilities.MaxBatchSize`, and the host fails at start, naming both numbers, if the subscription needs more. No built-in transport declares one, so the check never fires today. Azure Storage Queues fetches 32 messages per poll, but that is a choice of the adapter, not a hard limit.

## Telemetry

A batch is one `process` span, a new root with a link to the producer context of each message. It carries `messaging.batch.message_count`. Per-message outcomes are in metrics, not spans, because a hundred child spans per batch would cost more than they show.

| Metric | Meaning |
|---|---|
| `sinew.batch.size` | Messages per batch, tagged `sinew.trigger` (`size` or `time`) |
| `sinew.batch.wait` | Time from a batch's first message to hand-over, the latency batching adds |
| `sinew.batch.duration` | Handler and commit time, tagged `sinew.outcome` (`committed` or `failed`) |
| `sinew.batch.isolations` | Batches rolled back and rerun message by message |

## Limits

- With several tenants the open batches share the receiver's slots, so batches close by time more often. Raise `MaxConcurrentBatches` if tenants are many.
- A stop can wait up to `MaxWait` for a partial batch to be handed over.
- The batch runs under the cancellation token of its first message. A message already in a running batch cannot be withdrawn when the host stops; if it commits, its redelivery is an inbox duplicate.
- A failing commit that is not caused by one message (the database is down) isolates and fails each message in turn, which costs N extra attempts against a database that is already failing.
