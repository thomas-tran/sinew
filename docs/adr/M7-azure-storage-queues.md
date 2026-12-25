---
title: "M7: Azure Storage Queues transport"
description: Decision on the Azure Storage Queues transport, its limits and its startup refusals.
type: design
area: transports
verified: 0e051d9
---

# M7: Azure Storage Queues transport

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: Azurite 3.38.0. Not verified: a real storage account. Not built: claim check, a poison queue.
:::

**Status:** Accepted by the product owner on 2026-12-06; implemented · **Roadmap:** M4 item in `docs/engineering/v1-plan.md`, section "Why Azure Storage Queues is in 1.0" · **Scope:** `src/Transports/Sinew.Transport.AzureStorageQueues`, `samples/StorageQueuesShop`, tests against Azurite

## Context

Storage Queues is the cheap Azure queue: no namespace to size, a few operations per message, and the usual first queue for Azure Functions and Container Apps. The 1.0 plan adds it as the second transport that passes the conformance kit, so the transport interface is tested against a broker that is very unlike the in-memory one. The plan states its limits: no topics, no ordering guarantee, no native duplicate detection, no dead-letter queue, 64 KB messages, and a 7-day cap on invisibility.

The invariant this adapter protects: **it never claims more than the service does, and a configuration that needs more fails when the sender or receiver is created.** Delivery guarantees stay with the framework (outbox, inbox, retry policy); the adapter only moves envelopes and reports what is native.

## Limits of the service that shape the design

| Limit | Value | Consequence here |
|---|---|---|
| Message size | 64 KiB of text; 48 KiB of bytes when Base64 encoded | The largest frame is 49152 bytes (headers, payload and 5 framing bytes). `Capabilities.MaxMessageBytes` is that number. |
| Invisibility (`visibilitytimeout`) | 0 to 7 days, whole seconds | Native delay up to 7 days. Delays and retry delays round up to whole seconds, so a message never arrives early. |
| Message time to live | 7 days by default; may be set to never | The adapter sets never. A default expiry would delete messages silently after a week of outage. |
| Dead-letter queue | None | `DequeueCount` is the only signal. See "Reject" below. |
| Ordering | Best effort FIFO, none with competing receivers | `OrderingModel.None`. |
| Duplicate detection | None | The consumer's inbox is the authority, as for every transport. |
| `Get Messages` | At most 32 per call | A poll asks for min(free slots, 32). |
| Put | One message per request | A batch is a sequence of puts. |

## Decisions

### 1. One binary frame, Base64 by the client

Options for carrying `Headers` and `Payload` in one queue message:

| # | Option | Verdict |
|---|---|---|
| A | JSON document `{headers, payload: "<base64>"}`, sent as text | Rejected: the payload is Base64-encoded inside the JSON and the headers stay readable, but the budget is awkward to state (payload grows by a third, headers by one). |
| B | **Binary frame (format byte, header length, headers as JSON, payload bytes), sent as `BinaryData` with the client's `MessageEncoding.Base64`** | **Chosen.** Everything is encoded once. The limit is exact: a frame of at most 49152 bytes encodes to at most 65536 characters. A test sends a frame of exactly that size to the service. |
| C | Payload as a queue message, headers as message metadata | Not possible: queue messages have no properties. |

The format byte lets a later layout coexist. A message that is not this frame (text that is not Base64, or Base64 of something else) is a foreign message, see decision 6.

Cost: queue messages are not human-readable in Storage Explorer. The headers are JSON inside the Base64, so a person can decode one by hand.

### 2. Oversize is a send failure, not a truncation or a silent split

A frame above 49152 bytes fails that message with an `ArgumentException` that names the size, the limit and claim check. Claim check is planned and not built; the message says so. The failure is raised as `SendBatchException` for that index and every later one, with earlier messages already sent, which is the prefix rule the relay uses (accepted rows are marked, the rest are released). **Consequence: an outbox row that can never fit blocks its shard, because the relay retries it with backoff for ever.** That is the relay's behaviour for any permanently failing row and is not changed here; claim check is the fix.

### 3. Delay is the initial visibility timeout, capped at 7 days

`OutgoingEnvelope.DeliverAt` becomes the visibility timeout of the put. More than 7 days fails that message with an explanation that the store keeps long schedules. Today the relay passes `DeliverAt = null`, so the store releases rows when due and the adapter's native delay is used only once the relay hands off early (the `ScheduleHandOffWindow` in the design). The capability `MaxDelay = 7 days` lets the host check at startup that its hand-off window is within the cap; **the adapter itself can only reject a too-distant message when it is sent**, because the delivery time is data, not configuration.

### 4. Receive: poll, lease, renew, settle

- **Polling.** `ReceiveMessages` with `VisibilityTimeout` (default 30 s). Idle polls back off from 100 ms to 2 s; failed polls back off the same way. Each poll is a billed transaction, so `MaxPollInterval` trades latency after a quiet period against cost. Neither the defaults nor the cost has been measured.
- **Backpressure.** One slot per in-flight message. A poll asks for no more than the free slots, and a slot is held until settlement, so a leased message never waits for a handler and `MaxInFlight` is exact. The kit and a specific test assert the peak.
- **Lease renewal.** While a handler runs, `UpdateMessage` renews the lease every half visibility timeout, up to `MaxLeaseRenewal` (default 30 minutes). Every renewal returns a new pop receipt and only the latest is valid, so renewal and settlement are serialised per message. If the service no longer knows the message (cleared, deleted, expired pop receipt) or renewal fails until the lease has run out, the handler's token is cancelled, `sinew.consumer.lease.lost` is counted and the later settlement does nothing: another receiver has the message or will get it, and the inbox absorbs the duplicate.
- **Delivery count.** `DequeueCount`. It rises on every receive, not on renewal or visibility changes, so the retry and quarantine rules of `MessageConsumer` work unchanged.
- **Settlement.** Complete deletes. Retry changes the visibility to the delay (rounded up; a delay above 7 days throws). A handler that throws before settling is treated as a crash: the message is left and returns when its lease lapses. Deferred keeps renewing until the host settles; a second settlement throws, as in the in-memory transport.
- **Stop.** Fetching stops, in-flight handlers get the drain time, then handlers are cancelled and unfinished messages are made visible at once (`RetryUnfinished`) or left until their lease lapses.

### 5. Reject deletes, and no poison queue

`SettlementDecision.Reject` means "not redelivered". Storage Queues cannot dead-letter, so the options were:

| # | Option | Verdict |
|---|---|---|
| A | **Delete the message and log a warning** | **Chosen.** The framework "has already recorded why" (the consumer logs and counts the rejection); the durable record is the database quarantine planned for roadmap 0.3. |
| B | Copy the message to a sibling `<queue>-poison` queue first (the Azure Functions convention) | Rejected for now. It creates a second dead-letter store that the framework does not own: no replay tool, no retention rule, no cost accounting, and a message could be copied and then fail to delete. If quarantine (0.3) turns out not to be able to keep the payload, revisit. |
| C | Leave it to reappear until an operator acts | Rejected: an unbounded hot loop. |

**What this means today:** until the quarantine store exists, a rejected message's content is gone from the broker, and its only trace is a log line and the consumer's `rejected` counter. That is the main reason Service Bus remains the recommended transport when dead-lettering matters.

### 6. Foreign messages are hidden, not deleted

A message in the queue that is not a Sinew frame is not ours to destroy. The adapter makes it invisible for `UndecodableMessageDelay` (default 1 hour), logs an error each time it is seen, and never delivers it. It stays in the queue for an operator. It does not count as a delivery and is never settled by the sink.

### 7. What the adapter refuses at startup

`CreateSenderAsync` and `CreateReceiverAsync` throw `NotSupportedException` with the reason and the alternative for: an ordered route or subscription, a topic template or topic patterns, and a consumer mode other than `Competing`. `MaxInFlight` below 1 and a handler timeout longer than `MaxLeaseRenewal` fail the same way. Options are validated when the transport is built. Queue names are validated against the Storage rules (3 to 63 characters, lower-case letters, digits and single hyphens, no leading or trailing hyphen); a name is never rewritten, because rewriting `a.b` and `a-b` to one queue would merge two destinations. `QueueNamePrefix` and a `QueueNames` map give the mapping.

**Not refused, and why.** `SenderDescriptor.Shards` greater than 1 is accepted: the relay sets it to the outbox shard count on every route, and it is not queue sharding. `OutgoingEnvelope.OrderingKey` is carried in the headers and not enforced: the contract registration (`AddContract(..., orderingKey:)`) sets keys on messages, and nothing in the relay marks the route ordered. The host that builds descriptors must set `Ordered` for routes whose contracts declare a key; the adapter then refuses them. Until it does, a keyed contract on this transport silently has no order. This is an open point for the consumer host work, not a property of the adapter. `OutgoingEnvelope.Topic` is the envelope subject and is carried in the headers; there is no topic routing.

### 8. Capabilities

`PerMessage` settlement, `OrderingModel.None`, no native deduplication, native delayed delivery up to 7 days, no dead-letter, lease renewal, `MaxMessageBytes` 49152, no broker-side filtering, no per-key ordering across consumers. The existing `TransportCapabilities` record already carried everything needed; no SPI type was added or changed. The kit exercises send, batch order, size at the declared limit, complete, retry delay, reject, deferred and redelivery after a failed consumer; renewal, native delay and the 7-day cap are covered by this package's own tests.

### 9. Client construction

The adapter owns the `QueueClientOptions` because Base64 encoding must be set on the client, and the client cannot be inspected afterwards. The public constructor takes `Func<QueueClientOptions, QueueServiceClient>`; the registration has a connection-string overload and a factory overload for managed identity (`TokenCredential`). The `MessageDecodingFailed` event of the client is handled, because without a handler the client drops the message from the result and it reappears unnoticed.

## Consequences

- Sends are sequential, one request per message. Order within a batch is kept (the kit asserts it) and the prefix rule is exact, at the price of one round trip per message. Throughput is not measured.
- A put whose response is lost may have succeeded; the relay resends the same message ID and the inbox absorbs the duplicate. The same holds for a delete that fails after the handler committed.
- The in-memory store plus this transport is a valid demonstration setup but loses the outbox on restart; the sample says so.
- Queue metrics: `sinew.consumer.lease.lost` with `messaging.system=azure_storage_queues` and `messaging.destination.name`. Nothing else was added.

## Verification and what is not verified

Verified on 2026-12-06 on Windows with Docker Desktop and Azurite 3.38.0 (`--skipApiVersionCheck`, because the SDK's service version is newer than the emulator's): the transport conformance kit (8 cases) and 27 specific cases (see the guide page for the list), 6 end-to-end cases through the outbox relay and `MessageConsumer`, and 40 unit cases that need no Docker.

**Not verified:**

- **Real Azure behaviour.** Azurite is an emulator. Whether the real service enforces the 64 KiB limit on the Base64 text exactly as Azurite does, how it counts the XML envelope, its throttling and its error codes (the adapter treats HTTP 404, `MessageNotFound` and `PopReceiptMismatch` as a lost lease) have not been checked against a storage account.
- **Throughput and latency.** No measurement. Sequential sends and polling at up to 2 seconds are likely to be the limits; this is a design expectation, not a result.
- **Cost.** No figure. A poll of an empty queue is a billed transaction; `MaxPollInterval` and the number of receivers set the floor.
- **Entra ID authentication.** The factory overload accepts a `TokenCredential`; no run used one.
- **Native AOT and trimming.** The package is marked AOT-compatible and builds without warnings; it was not published with Native AOT, and `Azure.Storage.Queues` was not checked under trimming.
- **Ordering semantics with several receivers on real Azure.** Not exercised beyond the kit's single in-flight case.
- **`net11.0` of Azure.Storage.Queues.** It resolves to its `net10.0` assets.

## Revisit when

- The quarantine store (0.3) is built: confirm that Reject-as-delete loses nothing the store needs.
- Claim check is built: an oversize row should be diverted instead of blocking its shard. Done with [ADR M19](/adr/M19-claim-check) for a service that registers a store.
- The consumer host marks ordered routes: add a test that the host and this adapter agree.
- A storage account is available to CI: run the same suite against it nightly.
