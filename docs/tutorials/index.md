---
title: Tutorials
description: A six-part track that builds the running e-commerce scenario (Orders, Inventory, Notifications) from one handler to a saga on a queue transport.
type: tutorial
area: introduction
verified: 5457b84
---

# Tutorials

::: info Status
Built. Tested on .NET 10 and .NET 11. Every C# block in the track comes from a compiled project under `samples/` or from `tests/DocSamples.Tests`. Verified against: in-process fakes, PostgreSQL in a container, Azurite and the sample tests. Not verified: any real Azure service. Tutorial 1 uses the `Sinew` package from nuget.org. Tutorials 2, 3 and 6 build on samples under `samples/` that reference the repository source. Tutorials 4 and 5 use `samples/AspireShop`, which references the `1.0.0-rc.2` packages from nuget.org and targets `net10.0` only.
:::

The track teaches Sinew by building one shop. Each tutorial starts from what the previous one left working and ends with a checkpoint that shows what you should see. Do them in order the first time.

| Step | Tutorial | You add | Sample |
|---|---|---|---|
| 1 | [First handler](/introduction/getting-started) | A query, a validated command and a local event | `samples/GettingStarted` |
| 2 | [Add the pipeline](/tutorials/add-the-pipeline) | A timing behavior, a before hook, validation checked by a test | `samples/DocSamples` (Middleware, Validation) |
| 3 | [Reliable messaging with the outbox](/tutorials/reliable-messaging-with-the-outbox) | `OrderPlaced` saved with the order and sent by a relay | `samples/OutboxShop` |
| 4 | [Consume with the inbox and handle failures](/tutorials/consume-with-the-inbox) | The inventory consumer, a retry policy, quarantine and replay | `samples/OutboxShop`, `samples/AspireShop` |
| 5 | [A saga across services](/tutorials/a-saga-across-services) | An order saga with a timeout | `samples/AspireShop` |
| 6 | [Run on Azure Storage Queues](/tutorials/run-on-azure-queues) | A queue transport, and the Service Bus configuration | `samples/StorageQueuesShop`, `samples/DocSamples` |

## What you need

- The .NET 10 SDK.
- A clone of the repository.
- Docker, from tutorial 3 on (PostgreSQL) and for tutorial 6 (Azurite).

## Where to go after the track

The [use cases](/use-cases/) apply the same pieces to a stated problem and discuss the alternatives, and the [e-commerce series](/use-cases/ecommerce/) follows one order through four of them. The [how-to guides](/guide/) cover one task each. The [learning path](/introduction/learning-path) shows the whole order.

The tutorials do not replace the concept pages. When a step uses an idea you have not met, it links to the [concept](/concepts/) that defines it.
