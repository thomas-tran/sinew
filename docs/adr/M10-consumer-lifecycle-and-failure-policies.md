---
title: "M10: Consumer lifecycle, failure policies and quarantine"
description: Decision on the consumer lifecycle order, failure policies, store-less consumers and quarantine with replay.
type: design
area: messaging
verified: 0e051d9
---

# M10: Consumer lifecycle, failure policies and quarantine

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the in-memory transport, the in-memory and PostgreSQL stores. Not verified: any real broker, Native AOT of the new code. Not built: a CLI for quarantine, parking an ordering key behind a retried message.
:::

**Status:** Accepted by the product owner on 2026-12-07; implemented. Risks and their mitigations are recorded below; no real broker has run it · **Roadmap:** 1.7 (interop tier), 0.3 (error policies, quarantine and replay) · **Requirements:** SG-08 to SG-11, SG-10 folded into 0.3 · **Scope:** `Sinew.Messaging` (consumer, hosting, stores), `Sinew.Transport.InMemory`, `Sinew.Transport.AzureStorageQueues` (documentation only), `Sinew.Store.PostgreSql`, `Sinew.Testing.Conformance`, the guide page [Consumer lifecycle](/guide/messaging/consumer-lifecycle)

## Context

[ADR M3](/adr/M3-consumer-host) gave the consumer one fixed path: validate, dedupe, handler, commit, settle. Three adopters' needs do not fit it.

- A processor with no database of its own cannot open a transaction, and a framework that insists on one is not usable for it (SG-09).
- A service that must tell a downstream system "this message is done" needs a seam between "the handler committed" and "the broker was told". Without one it either does the call inside the transaction, where a failure rolls back real work, or after settlement, where a crash loses the call (SG-11, SG-08).
- A platform that retries on its own (a Service Bus maximum delivery count, an Azure Functions retry policy) is retried a second time by the framework's back-off, so one failure costs `n x m` attempts (SG-10).

Roadmap 0.3 adds a fourth need that touches the same code: a rejected message must be kept. Azure Storage Queues deletes a rejected message, so today the only record is a log line and a counter (see the Storage Queues entry in `docs/_authoring/ASSUMPTIONS.md`).

## Invariants

1. **No user code runs after settlement.** The consumer returns a decision; the transport settles after it returns. The consumer never settles itself.
2. **A message is not lost because a safeguard failed.** If a quarantine record cannot be written, the exception reaches the receiver and the message is not rejected: the broker redelivers it. A failing `OnFailed` hook, in contrast, is logged and counted and the decision stands, because the hook reports a decision that is already made.
3. **Hooks never run inside a database transaction.** `OnSucceeded` runs after the handler's transaction committed and was disposed.
4. **Existing code keeps compiling and behaving.** New members are optional or additive. A consumer with no new setting behaves as before.
5. **A store-less consumer never silently gets a store.** Anything that needs one fails with a message that names the consumer and the setting.

## Decisions

### 1. Lifecycle order and what each stage may do

| Stage | Runs | If it throws |
|---|---|---|
| Validate | wire profile, contract allowlist, decode, handler lookup | Reject (never retried: the input will not change) |
| Dedupe | `IDedupeStrategy`, in the handler's transaction | store failure goes to the failure policy |
| Handler | in the same transaction | rolled back; failure policy |
| Commit | the transaction | failure policy |
| `OnSucceeded` | after commit, transaction closed, lease renewed | not completed; failure policy; `OnFailed` |
| Failure policy | once per failed delivery | the exception reaches the receiver; no settlement, broker redelivers |
| `OnFailed` | before abandon or reject | logged, counted, decision stands |
| Quarantine write | after `OnFailed`, only for a reject, only when enabled | reaches the receiver; no settlement |
| Settle | the transport | lost lock counted and logged |

`OnSucceeded` runs on a redelivery whose inbox record says "duplicate", with `IsDuplicate` set. The alternative, skipping the hook for a duplicate, loses the hook for good when the first delivery committed and then failed in the hook. The price is that the hook is at least once and must tolerate a repeat; `IdempotencyKey` is given for that.

### 2. Settlement decisions carry a description and properties

`SettlementDecision` gains `Description` and `Properties`, with factory overloads that default both to `null`, so every existing call compiles. `IReceivedMessage.SettleAsync(SettlementDecision)` is a default interface member that maps to the existing complete, retry and reject calls, so no existing implementation breaks and a transport that can record details overrides it. Of the shipped transports only the in-memory one records them; Azure Storage Queues has no dead-letter queue and documents that the details are dropped. The consumer puts only the exception type (never its message, which can quote payload content) into the properties.

A lost lock during settlement is counted (`sinew.consumer.lease.lost`) and logged, not thrown. Storage Queues already did this; the contract is now written on the interface and the conformance kit has a case for details not changing the outcome.

### 3. Store-less consumer (SG-09)

`UseMessageStore = false` is a subscription option and a `MessageConsumerOptions` member. The consumer opens no transaction and writes no inbox record. `Dedupe` may be the default or `HandlerIsIdempotent` and in both cases means exactly that: a message the broker delivers twice runs the handler twice. A store-needing strategy is refused at configuration time. `ConsumeContext.Transaction` and `StageAsync` throw with an explanatory message, and work that a handler starts through the DI scope (a scoped transaction, an idempotent call) fails the same way through an internal marker on the scope's transaction accessor (`UseNoStore`). The alternative was a handler that reaches for the ambient scope and silently receives a store transaction of its own.

### 4. Failure policy (SG-10)

`IFailurePolicy.DecideAsync(FailureContext, ct)` returns `FailureDecision` (`RetryLater(delay?, description?)`, `Reject(reason, description?)`, `Abandon()`). It sees handler and `OnSucceeded` failures. It does not see refusals (an unknown contract, `RejectMessageException`): those are final by contract.

| Built-in | Behaviour | Use when |
|---|---|---|
| `ExponentialRetry(maxAttempts, baseDelay, maxDelay)` (default) | Delay doubles per delivery up to the cap; rejects as `RetriesExhausted` at `maxAttempts` | The broker has no retry of its own |
| `BrokerManaged` | Settles `RetryLater` with no delay, counts nothing, calls `OnFailed` once | The broker or platform owns retry and dead-lettering |
| `Custom(func)` | Your function | Per-exception rules |

When no policy is set the consumer builds `ExponentialRetry` from the existing `MaxDeliveryAttempts`, `RetryBaseDelay` and `RetryMaxDelay`, without the factory's argument validation, so a configuration that worked before still does. The factory validates its arguments; the legacy path does not, on purpose. Amended 2026-12-13: the legacy path now refuses a negative `RetryBaseDelay` or `RetryMaxDelay` when the subscription or consumer is built, because no transport could honour a negative delay and the ordered sink holds a key for `RetryMaxDelay`. It still allows zero and a maximum below the base delay, which the policy clamps.

`BrokerManaged` has a hazard that is not Sinew's to fix: with no maximum delivery count on the broker, a poison message is redelivered for ever. The guide says so next to the option.

### 5. Hook lease renewal and its limit

While a hook runs, the consumer calls `RenewLeaseAsync` once at the start and then every `HookLeaseRenewInterval` (default 10 s) on a `PeriodicTimer`. A failed renewal is logged and does not fail the hook. A transport that cannot renew ignores the call. The limit is the transport's: Azure Storage Queues stops extending at `MaxLeaseRenewal`, after which another receiver gets the message and the hook runs again there. The guide states this; no value of the interval can remove it.

### 6. Quarantine and replay (roadmap 0.3)

Roadmap 0.3 and the v1 plan mark quarantine as 1.0 scope, so it is built, in the following shape.

- **Opt-in per subscription**, `QuarantineRejected`, default off. The alternative of defaulting on changes what a store holds for every existing deployment and needs a retention story that does not exist yet.
- **A store capability, not a store requirement.** `IQuarantineTransaction` is tested with `is` on the transaction, like receipts and recurring schedules, so a store adds it without a breaking change and the existing conformance classes are untouched. The in-memory and PostgreSQL stores implement it. The EF Core store does not: its schema is the application's, and adding a table to it is a migration decision that belongs to the adopter. Enabling the setting on a store without support fails when the host starts, not at the first rejection.
- **What is stored**: consumer name, tenant, message ID (null when the envelope could not be read), reason, description, delivery count, the payload bytes as received (an encrypted payload stays encrypted), and an opaque envelope blob (headers and native broker fields, versioned JSON via `Utf8JsonWriter`/`JsonDocument`, so it is AOT-safe) that lets a replay go through the same wire profile as the first delivery.
- **Written after `OnFailed`, in its own transaction**, so the handler's work has already rolled back and a hook that changes external state is not undone by it. A redelivered rejection is written once: an active record for the same tenant, consumer and message ID makes the second add a no-op (a partial unique index in PostgreSQL, a held-key map in memory).
- **Replay is through the consumer that rejected it.** `QuarantineService.ReplayAsync` rebuilds the envelope, runs `MessageConsumer.OnMessageAsync` with a detached `IReceivedMessage` and resolves the record only if the decision is Complete. Delivery count restarts at 1. A crash between the handler's commit and the resolve leaves the record active; the next replay finds the inbox record, acknowledges without running the handler again (inbox dedupe) and resolves.

| Option for where replay runs | Verdict |
|---|---|
| Re-send to the broker | Rejected. Needs the original route and wire profile at replay time, can reorder, and a broker with duplicate detection may drop it |
| Run through a fresh consumer built from configuration | Rejected. Two code paths that must agree |
| Run through the subscription's own consumer | Chosen. One path; the allowlist, dedupe and handler are the ones that refused it |

### 7. Not built

- A CLI command for list, replay and discard. The service is the operator surface; roadmap 0.3 asks for a CLI command and 3.4 lists quarantine commands. Open.
- Retention or deletion of resolved records. They stay.
- A circuit breaker (roadmap 0.3 lists one). Built later, see section 8.
- An audit trail of who replayed or discarded. The service does not know the caller.
- Quarantine in the EF Core store.
- Parking a key so later messages for the same ordering key wait. Roadmap 0.3's "other messages on the shard continue" is met for a rejected message (the consumer returns and the next message is handled); a message that is retried still holds its place in the broker's order, as before.

::: warning Later changes
Retention, an audit actor on replay and discard, and quarantine in the EF Core store were built afterwards: see [ADR M14](/adr/M14-retention-and-receiver-supervision). Where this ADR says they are not built, M14 supersedes it.
:::

### 8. Circuit breaker (2026-12-23)

**Proposed by the implementer, not yet reviewed.**

A downstream outage used to spend the delivery attempts of every message and then reject messages that were not at fault. `SubscriptionOptions.CircuitBreaker` pauses the subscription instead.

| | Option | Verdict |
|---|---|---|
| A | Keep receiving and hold or abandon messages while open | Rejected. A held message loses its lease and an abandoned one loses a delivery attempt, which is what the breaker is there to save. |
| B | Leave it to a resilience pipeline inside the handler | Rejected as the only answer. It fails fast, but the message still fails and is retried. It stays the right tool for a single outbound call. |
| C | **Stop the receiver and start a new one after the break** | Chosen. The messages stay in the broker. The supervisor that replaces a dead receiver already does both halves, for every transport. |

The consumer records each outcome where it calls the failure policy, so in-process retries of an ordered subscription and the isolated messages of a batch count too. After the break one outcome decides: a success closes the breaker, a failure opens it again. The trial is not limited to one message, and messages keep arriving until the receiver has stopped, so a pause can cost a few attempts; limiting it would need a second receiver with other settings. State is per instance. It is off by default.

## Consequences

**Cost.** A rejected message adds one transaction (one insert) when quarantine is on. Nothing changes on the success path except one allocation when `OnSucceeded` is set (the context) and a renewal task for its duration. There are no benchmarks in this change; no performance claim is made.

**Operations.** New metrics: `sinew.consumer.hook.failures` (`sinew.hook`), `sinew.quarantine.added` (`sinew.reason`), `sinew.quarantine.resolved` (`sinew.resolution`). The quarantine table grows with every rejection and is never trimmed: an operator must watch `sinew.quarantine.added` and clean the table by hand until retention exists. Payloads are stored as received: a payload that is plaintext on the wire is plaintext in the table, so the table needs the same access control as the outbox.

**Schema.** PostgreSQL gains a `quarantine` table created by the existing idempotent `CREATE TABLE IF NOT EXISTS` script. The schema version is not bumped because the change is additive; a database created earlier gets the table the next time the schema script runs. Downgrading leaves an unused table.

**Failure modes.**

| Failure | Behaviour |
|---|---|
| Quarantine store down at a reject | Exception to the receiver; message not settled; broker redelivers; the consumer rejects and tries again |
| Process dies after the quarantine commit, before settlement | Redelivery; the second add is a no-op; the message is rejected again |
| Replay handler commits, resolve fails | Record stays active; the next replay acknowledges via the inbox |
| Store without support, setting on | Host start fails with the consumer name |
| Hook outlives the transport's lease ceiling | The message is redelivered while the hook runs; the hook runs again elsewhere |

**Compatibility.** `SettlementDecision` is a positional record struct; its constructor gained two optional parameters, which is source-compatible and binary-incompatible. Nothing has shipped, so this is recorded and not mitigated. `IReceivedMessage` gained a default member, which is compatible.

## Review items

- Should quarantine default on once retention exists?
- Should `OnSucceeded` skip duplicates? The answer here keeps the hook at least once; adopters who cannot tolerate a repeat will ask.
- Should a custom failure policy see refusals? Kept final here; a policy that wants to change a `NoHandler` rejection cannot.
- The audit trail and the CLI are open, and a Service Bus transport must implement `SettleAsync` with real dead-letter reason and description.

## Risks accepted and how each is mitigated

Accepted on 2026-12-07. Each risk was found while building. The mitigation says what limits the harm; the residual says what is left.

| Risk | Mitigation and why it is enough | Residual |
|---|---|---|
| `BrokerManaged` can redeliver a poison message for ever when the broker sets no maximum delivery count | It is opt-in and never the default. The default `ExponentialRetry` always ends in a reject. The guide carries a warning, and the Service Bus transport sets a maximum delivery count, so the broker this policy is meant for does dead-letter | A custom broker with no limit still loops. Alert on `sinew.attempt` rising without bound |
| A hook that outlives the transport's lease runs twice | The consumer renews the lease while hooks run (10 s default) and the guide states the ceiling per transport. `OnSucceeded` is documented as at-least-once, so "make the hook idempotent" is stated where hooks are described | A hook longer than the transport ceiling still repeats. That can be bounded, not prevented |
| The quarantine table is never trimmed and stores the payload as received | Quarantine is off by default. ADR M14 adds retention for resolved rows, so the growth risk has a control. The guide says the table needs the outbox's access control, and encrypted bodies stay encrypted in it | Plaintext on the wire is plaintext in the table. The operator controls access |
| Replay and discard had no audit | ADR M14 adds a required actor and resolution note, recorded on the row and logged | The actor is not authenticated (see M14) |
| A custom policy cannot see refusals (unknown contract, ID conflict) | Refusals are final by design: retrying cannot change the outcome, so letting a policy retry them would only waste attempts | None intended |
| `SettlementDecision` is binary-incompatible | Nothing has shipped, so no consumer breaks. The change is source-compatible and 1.0 freezes the shape | None before 1.0 |
