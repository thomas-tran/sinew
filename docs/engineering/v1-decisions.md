# Decisions for the 1.0 freeze and release

Written 2026-12-07 against `develop` at `61da414`. This page is for the product owner. It lists every decision that has to be made before the public API is frozen and 1.0 is released. Each item says what the question is, why it cannot wait, the options, a recommendation, the cost, and what happens if you defer it.

Nothing here changes product code. The recommendations are mine. Where I checked something in the code I name the file. Where I did not check, I say so.

## Owner decision, 2026-12-07

The product owner accepted every recommendation in this pack, as written. The work is tracked in three streams: API shape (visibility, renames, `ReadOnlyMemory<byte>`), behaviour (quarantine authorisation and tenancy, `VerifyOnStartup` default, outbox shard isolation, envelope size limit, a tag-on-branch check in the release workflow) and wording (the contradictions listed in the items, AOT claims, licence rule, support window, documented limits for F2, F7 and F9). The clock-skew probe and the opt-in outbox quarantine are deferred to 1.1 as the pack recommends. Items 11 (release mechanics) need the owner to act and are listed in the item.

## How to use this page

- Start with the summary table at the end. It has one line per item.
- "Blocks the freeze" means the item changes a public type or a default that cannot change after `PublicAPI.Shipped.txt` is written. "Blocks the release" means the 1.0 tag should not be pushed until it is done.
- Effort is my rough estimate for one person who knows the code: S is under half a day, M is one to two days, L is more.
- Confidence is my confidence that the facts in the item are right. Estimates of effort are guesses.

## Two rules that explain most recommendations

1. **Hiding is reversible, exposing is not.** A type made `internal` now can be made public in 1.1 without breaking anyone. A public type can only be removed in 2.0. When a type has no use outside the package, hide it.
2. **A default is part of the contract.** After 1.0, changing what a setting does when nobody sets it is a behaviour change, and [SUPPORT.md](../../SUPPORT.md) calls that a major change. A new option with the old behaviour as default can be added in any minor release. So the question to ask for each item is: which default will we be stuck with?

One more fact helps with item 1. Adding a constructor overload or a new `init` property to a public type is not a breaking change. Only removing or changing a signature is. So a frozen constructor is cheaper than the API review made it sound: a new dependency can arrive as a new overload.

---

## 1. Public API review decisions

Source: [public-api-review.md](public-api-review.md). Every flag was checked against the code, the samples and the tests. Three of the review's premises turned out to be wrong or incomplete (A1, A5, D1); they are marked.

**Question.** Which flagged types become `internal` or `EditorBrowsable(Never)`, which shapes change, and which names change, before the `Unshipped` files are moved to `Shipped`?

**Why before 1.0.** Each of these is a public type, shape or name. After the move, a removal, a rename or a signature change fails package validation and needs 2.0.

### 1.1 Type visibility (A1 to A9)

| # | Type | What I found | Recommendation | Effort |
|---|---|---|---|---|
| A1 | `AttributeValidationEngine` | The review says to make it internal. But the documented way to write a validator is `public sealed class PlaceOrderValidator(AttributeValidationEngine engine) : AttributeValidator<PlaceOrder>(engine);` (`docs/guide/handlers/validation.md`, `tests/Sinew.Validation.Tests/Shop.cs`). The generator finds validators as hand-written classes, so an open-generic registration cannot replace them. Hiding the engine changes that documented pattern. The type has no public members and an internal constructor, so freezing it freezes nothing | **Keep public.** Say in its XML comment that it exists only to be injected | none |
| A2 | `BackoffPolicy` | Used only by `OutboxRelay` and its own test (grep of `src`, `samples`, `tests`, `benchmarks`). `Sinew.Messaging` already grants `InternalsVisibleTo` to `Sinew.Messaging.Tests` | **Make internal** | S |
| A3 | `SagaTimeout` | No sample constructs it (two sample comments mention it). `SagaContracts.AddSagaTimeouts` registers it. Note: the wire shape (`SagaType`, `CorrelationId`, `SagaId`, `Generation`) is frozen by the golden wire name whether or not the C# type is public | **Make internal**, keep `SagaContracts.TimeoutWireName` | S |
| A4 | `JsonContractCodec<T>` | Referenced only in `ContractRegistry.cs` and its own file. The custom-codec path takes `IContractCodec<T>` (`ContractRegistryBuilder.Add(..., IContractCodec<T>, ...)`) | **Make internal** | S |
| A5 | `SagaHost` | The review says nothing in `samples` constructs it. That is wrong: `samples/AspireShop/AspireShop.Notifications/OrderSagaService.cs` builds `new SagaHost(...)` by hand, and `tests/Sinew.Messaging.Tests/DocSamples/MessagingSamples.cs` does too. There is no registration method for sagas on `SinewMessagingBuilder` (its members: `AddSagaTimeouts`, `Subscribe`, `SubscribeBatch` and others, no saga entry) | **Keep public.** Manual wiring is the only way to host a saga today. A `AddSaga` registration method is a feature for 1.1 | none |
| A6 | Public constructors of DI-resolved types | Four samples build `MessageConsumer` by hand (`AspireShop`, `EfCoreShop`, `MessagingAot`, `StorageQueuesShop`), passing `MessageSerializer` and `MessageStager` that they take from DI. Eight test projects construct serializer and stager directly. So the manual-wiring path uses those three constructors. `ReceiverMonitor` and `SubscriptionSinks` already have internal constructors | **Keep** the constructors of `MessageConsumer`, `MessageSerializer`, `MessageStager`, `OutboxRelay`. **Make internal** the constructors of `AzureServiceBusTransport`, `AzureStorageQueuesTransport` and `ServiceBusTriggerAdapter` (registration methods are the supported path, and this keeps SDK types out of constructor signatures). Add `InternalsVisibleTo` for their test projects | M |
| A7 | `SinewModuleAttribute`, `DispatchScope` | Generator-facing, no `EditorBrowsable(Never)` unlike `Route`, `EventRoute`, `RouteSupport`, `StreamRoute` | **Hide** with `EditorBrowsable(Never)`. Not an API change | S |
| A8 | `Infrastructure.AccessLevel`, `RouteKind`, `RouteDescriptor` | Read by the tool and the manifest. `IRouteManifest` is public, so the manifest consumers need them | **Keep visible** | none |
| A9 | Store, transport and wire-profile SPI (about 14 interfaces and their records) inside `Sinew.Messaging` | See 1.4 below | **Keep in the package, document as SPI, additive-only rule** | S |

### 1.2 Mutable shapes (B1 to B8)

| # | Item | Recommendation | Effort |
|---|---|---|---|
| B1 | `byte[]` on records | See 1.3 | M to L |
| B2 | Positional records likely to grow | **Keep positional. Adopt a rule: new members are added as optional `init` properties, never as constructor parameters.** Evidence the pattern works: `TransportCapabilities.MaxBatchSize` was already added this way (`TransportContracts.cs`). Counts differ slightly from the review: `OutgoingEnvelope` has 13 parameters, `SettlementDecision` has 5, `TransportCapabilities` has 11. Never add a `required` member to a type that third parties construct | S (one ADR paragraph and a review checklist line) |
| B3 | Options classes with public setters | **Keep.** Before 1.0, audit that each options class is copied at construction or documented as "set before the host starts". The review verified only `EntraAppOnly` | S to M (about 20 classes) |
| B4 | `MessageConsumerOptions` and `SubscriptionOptions` duplicate 12 to 13 setters | **Defer.** Putting a shared base class under two existing sealed classes later does not break callers (members move up, callers still resolve them). I did not run package validation to prove it | none now |
| B5 | `SagaState.Id` and `Version` setters | **Done.** Already `internal set` on `develop` (`Sagas/Saga.cs`, commit `da24a2b`, test `SagaStateShapeTests`) | done |
| B6 | Mutable collections on options | **Keep.** The options binder needs get-only collections. Keep the copy-on-build in `EntraAppOnly` | none |
| B7 | `Errors` as `IReadOnlyDictionary<string, string[]>` | **Keep.** The shape maps to the usual problem-details shape. Changing it buys little | none |
| B8 | `EntraAppOnlyOptions.ReportOnly` | **Keep**, with the warning in the XML comment and the denial counter that keeps counting | none |

### 1.3 `byte[]` on records (B1): the one expensive decision

**Question.** Change the payload and hash properties from `byte[]` to `ReadOnlyMemory<byte>`?

**Facts.** Record equality compares array references, and the arrays stay mutable after a store returns them. The transport side already uses `ReadOnlyMemory<byte>` (`OutgoingEnvelope.Payload`, line 305 of `TransportContracts.cs`), so the store side is the inconsistent half. Types affected: `OutboxMessage` (3 properties), `InboxEntry`, `SagaRecord`, `QuarantineEntry` (2), `ReceiptClaim`, `SerializedMessage` (2), `IdempotencyResult`. By file count of the type names: about 35 files in `src` and about 45 in `tests` and `samples` mention these types. That is my measure of the work, not a compile result.

| Option | Consequence |
|---|---|
| A. Convert now | Every store (in-memory, PostgreSQL, EF Core), the conformance kit and many tests change. Npgsql accepts `ReadOnlyMemory<byte>` for `bytea` as far as I know (not verified here). SQL Server through EF may need an array copy. After this the API is consistent and immutable |
| B. Keep `byte[]` | No work. Equality surprises and aliasing stay forever. Any later change is a 2.0 break across every third-party store |

**Recommendation: A, done first,** before the other API edits, so merges are simple. Reason: it is the only item in the review with a large cost after 1.0 and a moderate cost now. Medium confidence: the real-world harm of `byte[]` is small, and an owner who values speed over tidiness can reasonably pick B.

**Cost.** M to L (1 to 3 days), files in `src/Sinew.Messaging/Stores`, both store packages, `src/Sinew.Testing.Conformance`, tests. No ADR needed beyond a line in the review page. Run the conformance kit on both stores.

**If deferred.** B is chosen by default. Nothing breaks, and it is permanent.

### 1.4 Store and transport SPI in `Sinew.Messaging` (A9)

**Question.** Move the SPI (about 14 interfaces and their records) into its own package before 1.0?

| Option | Consequence |
|---|---|
| A. Keep in `Sinew.Messaging`, document which types are SPI, additive-only rule | No work on packages. About 1,200 members freeze together. Evidence the additive route works: ADR M14 added `IRetentionStore`, `IOutboxBacklogStore` and `IFaultReportingReceiver` as optional interfaces without breaking older stores and transports |
| B. Split into `Sinew.Messaging.Abstractions` | Cleaner dependency story for third-party authors. Moves about 137 types' worth of decisions, changes every first-party reference, package ID is permanent once published, and the generator, tests and docs follow. L effort and a new package to name and support |
| C. Mark the SPI `[Experimental]` for 1.0 | Keeps the freeze narrow. I did not check how package validation and the first-party packages react. Third-party authors must suppress a diagnostic |

**Recommendation: A.** There is no known third-party store or transport author yet, so the split solves a problem nobody has. The additive rule is already proven by M14. Cost: S, a docs page naming the SPI types, plus an ADR paragraph with the rule "the SPI grows only by new optional interfaces and `init` members".

**If deferred.** A happens by default. A split after 1.0 is possible but is a new package with type forwarding, which is much more work.

### 1.5 Third-party types in the public API (C1 to C6)

**Question.** Accept that Azure SDK, Npgsql and EF Core types appear in public signatures?

Facts: `UseAzureServiceBus` takes `Azure.Core.TokenCredential`; the Service Bus transport constructor takes `ServiceBusClient` (made internal in A6); the Functions adapter takes `ServiceBusReceivedMessage` and `ServiceBusMessageActions`; the Storage Queues registration takes a `QueueServiceClient` factory; PostgreSQL exposes `NpgsqlDataSource`, `NpgsqlConnection` and `NpgsqlTransaction` on purpose so application SQL joins the outbox transaction; EF Core exposes `DbContext`. Key Vault exposes no Azure type.

**Recommendation: accept all of C1 to C5.** They are the point of those packages. Add one paragraph to SUPPORT.md: a new major of an exposed third-party package is adopted in a Sinew major unless the old major stays supported. **Cost** S. **If deferred** nothing changes in code, but an adopter has no stated rule when `Azure.Messaging.ServiceBus` 8 arrives.

### 1.6 Name collisions (D1 to D4)

| # | Item | Recommendation | Effort |
|---|---|---|---|
| D1 | `Sinew.Infrastructure.RouteDescriptor` and `Sinew.Messaging.RouteDescriptor` | **Rename the messaging one.** The review suggests `SubscriptionRoute`. That is the wrong name: the messaging type is the send side (`ITransport.CreateSenderAsync(RouteDescriptor, ...)`, fields `Route`, `Destination`, `TopicTemplate`); the receive side is already `SubscriptionDescriptor`. Use `SenderDescriptor`. No file in the repository imports both namespaces today, so the clash only hits an adopter who uses the manifest API and messaging in one file. About 27 files mention the type; one guide page does. Still worth doing now because a rename after 1.0 is a break | M |
| D2 | `Sinew.Messaging.ISender` and `MediatR.ISender` (compat package) | **Rename the SPI** to `ITransportSender`. The compat type must keep MediatR's name, and migrating projects are the compat package's audience. Transport authors are fewer | M |
| D3 | `Sinew.Unit` and `MediatR.Unit` | **Keep.** Add a line to the compat page that they are different types | S |
| D4 | `Sinew.Compat.MediatR` declares the `MediatR` namespace | **Keep.** Add a line to the migration guide: remove the MediatR package | S |

**If any of 1.1 to 1.6 is deferred.** The type stays as it is for the whole 1.x line. For A2 to A4, A6, A7 and the renames that means permanent noise in IntelliSense and permanent names.

**Overall cost of item 1.** About 3 to 5 days if every recommendation is taken (B1 is most of it). Files: the `PublicAPI.Unshipped.txt` of each affected package, the types above, tests, one ADR ("Public API shape rules for 1.0") and updates to `public-api-review.md`. Then move the files to `Shipped` and set the package-validation baseline version in the build props (the step in [SUPPORT.md](../../SUPPORT.md) "Public API and breaking changes"). *Update 2026-12-08:* the files are moved; the baseline cannot be set before a package is published, so it is an empty switch that the maintainer fills in after each release ([release mechanics](release-mechanics.md)).

---

## 2. Quarantine API: authorization and tenancy (threat model F1)

**Question.** Is `QuarantineService` an operator-only API that the host application must protect, or should Sinew check the caller and scope by tenant?

**Why before 1.0.** The contract is the default. Today `ListAsync`, `GetAsync`, `ReplayAsync` and `DiscardAsync` check nothing and see every tenant (`src/Sinew.Messaging/Consumer/QuarantineService.cs`). The `actor` string is not authenticated, and ADR M14 section 7 says so. `QuarantineQuery` has no tenant filter, though `QuarantineEntry` stores a tenant (`QuarantineContracts.cs` lines 27 to 28 and 68 to 80). A deny-by-default check added after 1.0 would break existing callers. Adding an optional filter does not.

| Option | Consequence |
|---|---|
| A. Document as operator-only, add an optional `Tenant` filter to `QuarantineQuery` (null means all tenants, as today) | Additive. The host protects the endpoint. The Aspire sample does this with `RequireAuthorization(AdminPolicy)` (`samples/AspireShop/AspireShop.Inventory/InventoryApp.cs`). An app serving per-tenant admins can already call `GetAsync` and compare `Entry.Tenant` before replay |
| B. Add an `IQuarantineAuthorizer` called by the service, allow when none is registered | Additive, can follow 1.0. Default stays "allow", so it protects nobody unless configured |
| C. Derive the actor and scope from `ICallerContext` | ADR M14 section 7 rejected this: the service runs from tools and endpoints outside a dispatch scope, and a hidden default would record "system" for everything |

**Recommendation: A.** Say in the guide and the XML comment: "operator API, no authorization, protect it". Mark F1 in the threat model as "accepted, documented limit". Reason: the application owns the identity (M14 already decided this), and A is the smallest change that does not close a door.

**Cost.** S to M. Files: `QuarantineQuery` plus the filter in `InMemoryMessageStore`, `PostgreSqlMessageStore`, `EfCoreMessageStore`, a case in `QuarantineStoreConformanceTests`, `docs/guide/durability/quarantine.md`, `threat-model.md` F1 row, one paragraph in an ADR M14 addendum. Note that the quarantine guide still describes policies (`Sinew.Quarantine.Read`, `.Replay`, `.Discard`) that are not built. Its first paragraph says so, but the section on policies reads as if they exist; fix that wording in the same change.

**If deferred.** The behaviour stays as A without the tenant filter. An adopter running several tenants through one service must filter the list result themselves. Adding the filter later is still additive, so deferral is cheap. The decision to record "operator-only" cannot be skipped: a security reviewer will ask.

---

## 3. An unreadable outbox row blocks the relay

**Question.** What should the relay do when an outbox row's envelope cannot be read?

**Why before 1.0.** It is a guarantee about delay, and the failure matrix (`docs/guide/operations/failure-behaviour.md`, last row) documents it as a limit. How the row is handled is also visible in the store schema if a quarantine is added.

**What the code does** (`src/Sinew.Messaging/Outbox/OutboxRelay.cs`): `ToPrepared` throws `InvalidOperationException` when `EnvelopeFormat.TryRead` fails. It is called from `GroupByDestination`, before the send, inside `RunShardAsync`, outside the `try` that only handles cancellation. The exception leaves `RunOnceAsync`, which loops shards in order from 0 and stops at the first exception. So:

- The bad row's shard is blocked every cycle.
- **With more than one shard, every shard after the bad one is also not served**, because the loop never reaches it. The matrix says "the rows behind it in the same shard". `RelayFailureTests` uses one shard, so it cannot show this. I read it from the code and did not run it.
- The loop backs off up to `BackoffMax` (30 s) between cycles, so shards before the bad one slow down too.
- The other rows in the claimed batch stay claimed until the claim lapses.

**Two causes of "unreadable".** A row written by a newer build (envelope version above 2: `EnvelopeFormat.TryRead` refuses it) is fine data that an old relay should wait for; blocking is right, and the fix is to upgrade the relay. A corrupt row never becomes readable.

| Option | Consequence |
|---|---|
| A. Fail loudly, as now, plus per-shard isolation and a runbook | Isolation is a code fix with no API change: catch the exception per shard, record it, continue with the other shards. Needs a new log event and metric for "unreadable row" so an alert can name it. The runbook gives the SQL to inspect and remove a row |
| B. Skip and count | Breaks per-key order for an ordered key (later rows go out first) and loses nothing only if an operator can still find the row. Needs a way to mark the row (new status), so a store change |
| C. Outbox quarantine (move the row to a table, replay re-stages it) | Best operator story. Needs a schema change in three stores, a new optional store interface, a replay path, and tests. Biggest cost |

**Recommendation: A for 1.0, C as an opt-in 1.1 feature.** Reason: A fixes the part that is wrong now (shards starved), costs a day, and changes no public type. C can be added later as an optional interface and an opt-in `RelayOptions` policy with `Block` as the default, so nothing is lost by waiting. B is the worst of the three for ordered messages.

**Cost of A.** S to M. Files: `OutboxRelay.cs` (per-shard catch), `MessagingTelemetry`, a new test in `RelayFailureTests` with two shards, `failure-behaviour.md` (fix the last row and the "what is not covered" text), a short runbook in `docs/guide/operations`. The relay file is also product code that `wt/small-fixes` may touch; coordinate.

**If deferred.** A multi-shard deployment with one bad row stalls most of its outbox, and the docs understate it. I would not ship 1.0 with the docs as they are, even if the fix waits.

---

## 4. Clock skew is not detected or guarded

**Question.** What is the minimum protection against clock differences between hosts?

**Why before 1.0.** The 1.0 text must say what Sinew assumes. The fix itself can be additive.

**Facts.** Every time decision uses the calling host's `TimeProvider` and passes the value to SQL as a parameter. In `PostgreSqlMessageStore.cs` (lines 81 to 88, 223 to 245) lease expiry, claim expiry and due checks use `_time.GetUtcNow()`. A grep of `src/Stores` finds no SQL `now()`. So the database clock is not the referee, and two relays with different clocks disagree about whether a lease is live. The documented effects (`failure-behaviour.md`, clock rows and `ClockSkewTests`): a relay ahead sends scheduled messages early by the skew, a relay behind sends late, a relay ahead by more than `LeaseTtl` (default 30 s, `OutboxRelay.cs` line 28) can take a live lease and send a row twice, which the inbox absorbs. A consumer clock ahead of `ExpiresAt` rejects a message as `Expired` (`MessageSerializer.cs` line 374).

| Option | Consequence |
|---|---|
| A. Document only | Say: keep host clocks within a few seconds, far below `LeaseTtl`. No code |
| B. Skew probe | An optional store interface returns the database's current time. The relay checks it at start and every few minutes, logs a warning and sets the relay health check to degraded above a threshold (for example a quarter of `LeaseTtl`), and reports a gauge. Measures host against database, which bounds host against host. Error is about half the round trip |
| C. Use the database clock for all decisions | Strongest. Rewrites every store, and the tests that drive time with a fake `TimeProvider` stop working. Largest cost |

**Recommendation: A plus B.** A is mandatory for 1.0. B is the recommended minimum guard and is additive (an optional interface, like M14's), so it may follow 1.0 if time is short. C is not worth it.

**Cost.** A: S, edit `failure-behaviour.md` and the outbox guide with a number. B: M, one optional interface in the store SPI, implementations for in-memory (returns its own clock), PostgreSQL (`SELECT now()`) and EF Core (provider-specific, SQL Server `SYSUTCDATETIME()`), a health check change, a metric, tests with a fake store clock.

**If deferred.** Behaviour as today. The only risk is a silent duplicate send after a bad NTP day. The inbox keeps the effect once inside its window.

---

## 5. Replay after the inbox window (ADR M14 review item 2)

**Question.** Should replay skip the inbox check?

**Why decide now.** It sets what "exactly once" Sinew claims for replays.

**How it works** (`QuarantineService.cs`, `MessageConsumer.cs`). Replay runs the stored message through the same consumer, with the same dedupe strategy (`DedupeStrategies.Inbox` by default). A message that went to quarantine after a failure has no inbox record, because the handler's transaction and the inbox record roll back together (failure matrix, "Poison message"). So the inbox check does nothing for a normal first replay. It matters in one case: the handler committed (inbox row written), the process died before the quarantine record was resolved, and the record is replayed again. Inside the window the inbox says "duplicate" and the handler does not run twice. The `QuarantineService` remarks say the same, and say two operators replaying one record at once are serialised the same way. Retention deletes inbox rows after the configured window (minimum one hour, `RetentionOptions.cs`).

So the real risk is narrow: crash in the gap between handler commit and resolve, plus a second replay after the window. Also, a message with an expiry (`ExpiresAt`) cannot be replayed at all once expired, because replay goes through the same `Expired` check; the quarantine guide table says so for `Expired`.

| Option | Consequence |
|---|---|
| A. Keep: replay uses the inbox | Effectively once inside the window. Outside it, the narrow double run above. No code |
| B. Skip the inbox on replay | Every replay runs the handler. Removes protection for the crash gap and for two operators replaying together, even inside the window. Worse |
| C. Resolve the quarantine record in the handler's own transaction | Closes the gap completely, because handled and resolved commit together. An internal change to the consumer and the store transaction (the quarantine and inbox share one `IStoreTransaction`). Not public API, so it can follow 1.0. I did not check whether `MessageConsumer` has a clean place for a pre-commit step |

**Outcome (2026-12-10): C was built before 1.0** (commit 7f350a1), after an outside security review found that a discard between the replay's check and its resolve left the record `Discarded` after the handler ran. A replay now resolves the record in the handler's transaction. A consumer without a message store still resolves after the handler; the owner accepted that window for 1.0 on 2026-12-10 (item 12).

**Recommendation at the time: A for 1.0, and C as a later internal fix.** Keep the claim as "effectively once for store effects inside the inbox window, at least once outside it". Do not use the words "exactly once" anywhere. Cost: S (one paragraph in `docs/guide/durability/quarantine.md` and the retention guide, and mark M14 review item 2 as answered). **If deferred** nothing changes; A is the default.

---

## 6. ADR M9 sub-decisions (Key Vault provider)

Source: `docs/adr/M9-azure-key-vault-key-provider.md`, "Review questions for the product owner". The package is not tested against a real Key Vault and has no independent cryptography review (the ADR says so).

| Question | Options | Recommendation | Why it matters at the freeze |
|---|---|---|---|
| Re-wrap operation (unwrap with an old key version, wrap with a new one, keep the key ID) | Build now, or later | **Later.** Add `RewrapKeyAsync` in a minor release. Document that an old Key Vault key version must stay enabled while data keys it wrapped are in use (already in the ADR and the guide) | Adding a method is additive, and the value format already carries the version, so no format change. Deferral is cheap |
| `TokenCredential` overload | Add now, or never, or later | **Not before 1.0.** Invariant 3 says no secret enters the provider, and a `TokenCredential` parameter would let a client-secret credential in. It would also put `Azure.Core` into the public API, which the review (C6) praised the package for avoiding | Removing a public overload is impossible, adding is easy. Leave it out |
| `VerifyOnStartup` default | Off (now), on | **On.** `VerifyOnStartup` defaults to `false` (`KeyVaultKeyProviderOptions.cs` line 27). A wrong key URI or a missing permission then shows at the first message instead of at deploy. A service that must start during a Key Vault outage can set it to `false` in one line. Medium confidence; the ADR chose off for the outage case | A default is a contract (rule 2). This is the one M9 item that cannot be changed later |
| Package and folder name | Keep `Sinew.Messaging.KeyVault` in `src/Providers`, or rename | **Keep.** The folder is not API. The package ID is permanent once published, and it names what the package plugs into. `docs/reference/packages.md` already says the Key Vault provider moved to its own package; `Sinew.Cloud.Azure` is now only the planned Blob claim-check package | The ID cannot change after first push |

Also decide: accept the catalog-in-configuration model (decision 1 in the ADR). Recommended yes; a library-owned store is additive later.

**Cost.** `VerifyOnStartup` flip: S (options default, one test, guide `docs/guide/security/key-vault.md`, ADR text). The rest: S, record the answers in the ADR. **If deferred.** `VerifyOnStartup` stays off for all of 1.x.

**Contradictions to fix while there.** The ADR header says "Accepted by the product owner on 2026-12-07". `docs/engineering/stages.md` line 346, `roadmap.md` (lines 70 and 88), `v1-plan.md` (M4 row) and `docs/guide/security/key-vault.md` line 6 still say "Proposed". The ADR also says the package is marked `IsAotCompatible`; `src/Providers/Sinew.Messaging.KeyVault/Sinew.Messaging.KeyVault.csproj` has no such property. I did not edit those files; see the last section.

---

## 7. Licence exceptions (threat model F13)

Sources: [dependency-licences.md](dependency-licences.md), `build/licence-allowlist.json`, `engineering-standards.md` lines 54 to 60.

**Question.** `engineering-standards.md` says no commercial or source-available licence "in any project" and allows MIT, Apache-2.0, BSD, MPL-2.0 and similar OSI-approved. Which exceptions do you accept?

**Why before 1.0.** Release gate 3 says every dependency meets the rule. The allowlist holds the exceptions with notes "pending an owner decision".

| Package | Licence | Where | Ships to consumers |
|---|---|---|---|
| `Microsoft.Testing.Extensions.CodeCoverage` 18.12.0 | Microsoft terms, closed source, free to use | `tests/Directory.Build.props`, so every test project. `.github/workflows/_build.yml` line 39 runs `--coverage` | No |
| `Microsoft.Data.SqlClient.SNI.runtime`, `Microsoft.Identity.Client.NativeInterop` | Microsoft terms, binaries | Only through `Microsoft.EntityFrameworkCore.SqlServer` in the EF Core store tests and `samples/EfCoreShop` | No |
| `DispatchR.Mediator` and `.Abstractions` 2.3.1 | No licence element in the nuspec; the allowlist says upstream is MIT | `benchmarks/Sinew.Benchmarks` | No |
| `Npgsql` and `Npgsql.EntityFrameworkCore.PostgreSQL` | PostgreSQL licence (OSI-approved) | The first ships in `Sinew.Store.PostgreSql` | Npgsql yes |
| `Microsoft.NETCore.Platforms`, `NETStandard.Library`, `System.Security.Cryptography.ProtectedData` | Legacy `licenseUrl` only; upstream repos are MIT | Build time; ProtectedData reaches Azure SDK users | Last one yes |
| Service Bus emulator and SQL Server container images | Not open source. `.github/workflows/emulator.yml` sets `SINEW_ACCEPT_SERVICEBUS_EMULATOR_EULA` to record that the owner accepted the terms on 2026-12-07 | Nightly CI only; not a package dependency, so `LicenceTests` never sees it | No |

Not verified by me: the upstream DispatchR licence text and the claim that no packed `.nupkg` depends on the Microsoft packages (the grep shows they are referenced only from tests and a sample).

| Option | Consequence |
|---|---|
| A. Accept, and change the rule's wording | The rule says what is true: shipped packages and everything they depend on must be OSI-approved; test, sample and benchmark tooling may use Microsoft's free-to-use terms if listed in the allowlist with a justification. Edit `engineering-standards.md`, `dependency-licences.md`, the v1-plan gate 3 line. No code |
| B. Replace the coverage tool with an MIT one and keep SQL Server tests | Coverage tooling for the Microsoft Testing Platform from another vendor would be needed. I believe `coverlet` has such an extension but did not verify. CI line 39 and the test-plan page change. The two native SQL Server packages stay, because they come with the SQL Server EF provider |
| C. Remove the SQL Server provider from tests and the sample | Removes the two native packages. Also removes the only SQL Server verification (LocalDB) of the EF Core store, which 1.0 claims to support. Not recommended |
| D. Remove DispatchR from the benchmarks | Loses one comparison row |

**Recommendation: A, plus confirm the PostgreSQL licence counts as BSD-family (it is OSI-approved), and accept DispatchR after someone reads its LICENSE file.** Reason: none of these ships, none costs money, and replacing them removes real verification (coverage, SQL Server) to satisfy a sentence. The SBOM from `release.yml` lists test-only packages too and shows the licence as `NOASSERTION`, so say in the release notes that closed-source Microsoft tooling is used in tests.

**Cost.** S. Files: `engineering-standards.md` (the owner's file; I did not edit it), `docs/engineering/dependency-licences.md`, `build/licence-allowlist.json` justification text, `docs/engineering/v1-plan.md` gate 3. **If deferred.** `LicenceTests` still passes because the allowlist exists, but gate 3 stays "met only by exception" and any reader of `engineering-standards.md` finds the rule broken.

---

## 8. SUPPORT.md proposal

**Question.** Keep the support policy as proposed, in particular the 12-month security-fix window for a previous major?

**What it says** (`SUPPORT.md`): fixes for the latest minor of the current major; none for older minors of the current major; security fixes only for the previous major for 12 months after the next major ships or until Microsoft ends support of all its target frameworks, whichever is first. It says the 12 months depends on maintainer capacity and is unconfirmed. `CODEOWNERS` has one name (`* @thomas-tran`), and the policy says best effort with no response time.

**Why before 1.0.** `SupportPolicyTests` checks the file exists and is linked, and gate 10 wants the policy confirmed.

| Option | Consequence |
|---|---|
| A. Keep as proposed (12 months) | Nothing is owed until a 2.0 exists. A promise to adopters that a single maintainer must keep later |
| B. Shorter (6 months) or "latest major only" | Less to keep, weaker for adopters with slow upgrade cycles |
| C. Longer (24 months) | Needs more than one maintainer |

**Recommendation: A, reworded.** Replace "the 12-month figure is a proposal" with "best effort, starting when the next major ships, and the maintainers may change the window for a major that is not yet released". Reason: the clause costs nothing until 2.0 and the owner can still change it before then without breaking anyone. Also state in SUPPORT.md the third-party-major rule from item 1.5. Confirm the other rules too: patch only for the latest minor, deprecation lasts to the next major.

I did not recheck Microsoft's support dates in the .NET table (Nov 2028 for both `net10.0` and `net11.0`); the file says to check Microsoft's page.

**Small inconsistency.** `SECURITY.md` says only the latest commit on `main` receives fixes. `origin/HEAD` points at `main`, but CI, the docs links and all current work use `develop`. Decide which branch is the release branch (see item 11) and make both files say it.

**Cost.** S. **If deferred.** The wording stays "proposal"; the policy still applies.

---

## 9. Security items F7, F9, F2, F3

| Item | Fix before 1.0, or documented limit? |
|---|---|
| F7 idempotency results stored unencrypted | Documented limit |
| F9 CLI runs `dotnet build` on a project | Documented limit plus a visible notice |
| F2 caller kind heuristic | Documented limit, and decide the default now |
| F3 parser size limits | Fix: add a limit |

### F7: idempotency results are stored in plain bytes

`IdempotentExecutor` stores whatever bytes the `work` function returns (`IdempotencyResult.Result`). It is keyed by the request, not tied to a message, and does not use the message key provider. Neither `docs/guide/durability/idempotency.md` nor `idempotency-receipts.md` mentions encryption (grep for "encrypt" finds nothing in them). **Recommendation:** document now ("results are stored as returned; encrypt inside `work` or return no personal data"). An opt-in result protector can be added after 1.0 as an additive option. Cost S. If deferred: adopters whose handlers return personal data find out from the threat model, not the guide.

### F9: `dotnet sinew` builds an untrusted project

`TargetResolver.cs` runs `dotnet build` for a `.csproj` target (lines 51 to 62). That runs the project's MSBuild targets and analyzers. **Options:** notice and docs only; or require an explicit `--build` flag. The flag is cleaner but changes CLI behaviour that scripts may use, and before 1.0 is the cheapest time to do it. **Recommendation:** print one line before building ("building <project>: this runs the project's build code") and put the warning in the tool help and `docs/guide/diagnostics.md`, which does not mention it today. Reason: running the build is no more dangerous than opening the project in an IDE, and the assembly path (metadata only, no load) is already the safe route. Cost S. If deferred: the limit is only in the threat model.

### F2: the caller kind heuristic (needs a decision, not only a note)

`HttpCaller.From` (`src/Sinew.AspNetCore/HttpCaller.cs` lines 36 to 56): an Entra app-only policy runs first; otherwise a token with a `sub` claim that does not say `idtyp=app` becomes a User, and anything else a Service. So a service token from another identity provider that carries `sub` is a User. The threat model says other providers "need a custom mapper". I found no public mapper type: `HttpCaller` is internal and `Sinew.AspNetCore/PublicAPI.Unshipped.txt` lists only the registration, endpoint and Entra option types. An adopter could set the caller in their own middleware through `ICallerContextAccessor`; I did not verify that the endpoint helpers honour a caller set that way. **Options:** keep the heuristic and document exactly the rule; or add a public hook (additive, can follow 1.0). **Recommendation:** keep the heuristic for 1.0, document the rule in `docs/guide/security/access.md` and the HTTP guide, fix the threat-model sentence, and add the hook in 1.1 if someone asks. Reason: the heuristic is the default, so decide now that it is the contract. Cost S. If deferred: the default is the contract anyway.

### F3: size limits in the parser

The payload has a limit: `MessageSerializerOptions.MaxPayloadBytes` defaults to 1 MiB and is checked in `MessageSerializer.cs` (line 352). Identifiers are limited to 128 characters (`EnvelopeFormat.MaxIdLength`). I found no explicit limit on the whole envelope header or on other attribute values; only the transport limit bounds them. I did not check every attribute. **Recommendation: add a limit** (an options property for the envelope size, refusing larger envelopes with the existing `Oversize` reason) with a default well above the largest golden envelope, which I did not measure. Reason: introducing a limit after 1.0 can reject messages that were accepted before, which is a behaviour change. Cost S: `EnvelopeFormat`/`MessageSerializer`, an options property, a test, one guide line. If deferred: a later limit has to ship as opt-in, and the safe default stays unbounded.

---

## 10. Native AOT claims

**Question.** Which packages claim Native AOT and trimming at 1.0, and what does the text say?

**Why before 1.0.** The claims are in package metadata (`IsAotCompatible`, `IsTrimmable`, the `aot` tag) and in the README and guides. `AotClaimTests` (`tests/Sinew.Repository.Tests/AotClaimTests.cs`) allows a claim only after a sample published and ran.

**State in the code:**

| Package | Claim in the project file | Evidence |
|---|---|---|
| `Sinew`, `Sinew.Abstractions` | `IsAotCompatible` true | `samples/GettingStarted` and `GenericHandlers` publish with Native AOT |
| `Sinew.Messaging`, `Sinew.Transport.InMemory`, `Sinew.Store.PostgreSql`, `Sinew.Transport.AzureStorageQueues` | true, plus `IsTrimmable` | `samples/MessagingAot`: 0 warnings, five checks pass, `net10.0`, win-x64 on the author's machine. The Linux CI job had not run on that branch |
| `Sinew.AspNetCore` | true, plus `IsTrimmable` | `samples/ShopApi`, published and run in CI. Your list leaves it out; it is in `AotClaimTests` |
| `Sinew.Validation` | `IsAotCompatible` true and the `aot` tag | **No sample publishes it.** The flag means the analyzers were clean. It is in neither list of `AotClaimTests` |
| `Sinew.Transport.AzureServiceBus`, `Sinew.Transport.AzureFunctions`, `Sinew.Store.EntityFrameworkCore`, `Sinew.Compat.MediatR`, `Sinew.Testing`, `Sinew.Testing.Conformance` | `IsAotCompatible` false | Tested not to claim |
| `Sinew.Messaging.KeyVault`, `Sinew.Interop` | No property | Not claimed; ADR M9 says Key Vault is marked, which is wrong |

| Option | Consequence |
|---|---|
| A. Claim exactly the verified set; remove the Validation claim until a sample runs it | Honest and testable. Validation removal is S (project file, drop the tag, add it to the not-claiming list in `AotClaimTests`) |
| B. Keep Validation's claim | The one package that claims without evidence; the test cannot catch it |
| C. Verify Service Bus, Functions, Key Vault, Interop and Validation first | Each needs a sample publish. Azure SDK trimming is the risky part and nothing has been tried. L, and not a freeze item |

**Recommendation: A.** Suggested wording for the README, the support page and the release notes:

> Native AOT and trimming are verified on .NET 10 for these packages: Sinew, Sinew.Abstractions, Sinew.Messaging, Sinew.Transport.InMemory, Sinew.Store.PostgreSql, Sinew.Transport.AzureStorageQueues and Sinew.AspNetCore. Each was published with Native AOT and run by a sample in this repository with no warnings. Not verified: .NET 11, the Azure Service Bus transport, the Azure Functions adapter, the Key Vault provider, Sinew.Interop and Sinew.Validation. The EF Core store does not support Native AOT.

State the operating systems only after the Linux CI job has passed for `MessagingAot`.

**Fix existing text.** `docs/introduction/choosing.md` says "full Native AOT" (lines 79 and 126). That overstates the verified set. The README badge reads "dispatch and messaging", which is acceptable but should link to the list.

**Cost.** S. **If deferred.** Packages ship with an unverified claim on nuget.org.

---

## 11. Release mechanics the owner controls

I could not do any of these: they need your GitHub and nuget.org accounts. The steps below were checked against GitHub's and Microsoft's documentation pages today. Menu labels move, so treat the click paths as a guide.

**Never paste the NuGet key into a chat, an issue, a file or a commit.** Only you add it, in the GitHub settings page.

Facts about the repository that shape this:

- `.github/workflows/release.yml` runs on any pushed tag matching `v*`. Since `wt/behaviour` its `test` job fails unless the tagged commit is an ancestor of `origin/$RELEASE_BRANCH` (set to `develop` in the workflow's `env`; change it when the release branch is decided, item 8). Before that change it did not check.
- Its `publish` job uses `environment: nuget` and **nuget.org trusted publishing** (decided 2026-12-08, replacing the stored `NUGET_API_KEY` secret): the job has `id-token: write`, the `NuGet/login` action trades its OIDC token for a key that expires within minutes, and `dotnet nuget push` uses that key, one package at a time and without `--skip-duplicate`: a package already on nuget.org from the same commit is not pushed again, and one from another commit stops the release (`build/check-published-commit.sh`, added 2026-12-10). The trusted-publishing policy on nuget.org names this repository and `release.yml`. No long-lived key exists, so steps 11.2.4 and 11.3 below are no longer needed; they describe the earlier API key route and are kept for the record.
- The `publish` job comment says the environment has required reviewers. If the environment does not exist when the workflow first runs, GitHub creates it **with no protection and no secrets** (documented). Create it first.
- The repository owner and name used in the docs are `thomas-tran/sinew`. I do not know whether the repository is public or which plan it is on; rulesets and some environment rules depend on that.
- The release workflow has never run (`stages.md` line 99).
- The push step pushes one package at a time and reports every refusal (2026-12-10). One `dotnet nuget push` of a glob stopped at the first package nuget.org refused: `1.0.0-rc.1.1` reached nuget.org for 12 of 17 packages and `1.0.0-rc.1.2` for 3 of 17, and the log with the reason was not readable without a GitHub sign-in. The step now tries every package, prints each refusal, writes it as an annotation that names the package, and fails at the end if any was refused. The first run with it (`1.0.0-rc.1.3`) named the cause: nuget.org answered 400 "The package contains one or more duplicated files in the same folder" for `Sinew.Compat.MediatR`, which held `README.md` twice because its own `<None Remove>` still named the repository README that `Packaging.props` no longer packs. `PackageContentTests.Package_has_no_file_twice` now fails the build on that.

### 11.1 Protect `v*` tags

Why: anyone with write access can push a tag and start a release run.

1. Repository, **Settings**.
2. Left sidebar, under "Code, planning, and automation": **Rules**, then **Rulesets**.
3. **New ruleset**, then **New tag ruleset**.
4. Name it `release-tags`. Set enforcement to **Active**.
5. Under **Target tags**, **Add a target**, include by pattern `v*`.
6. Under tag protections, enable the rules that restrict creation, update and deletion of matching tags. (I am sure these rules exist from memory of the UI; the GitHub page I fetched did not list them.)
7. Under **Bypass list**, **Add bypass**, add the **Repository admin** role so you can still create release tags.
8. **Create**.

Not sure: whether rulesets are available for your repository's visibility and plan. If the page is missing, GitHub also had a separate "Tags" protection setting; I did not check whether it is still offered.

### 11.2 Create and protect the `nuget` environment

1. **Settings**, **Environments**, **New environment**, name `nuget`, **Configure environment**.
2. Tick **Required reviewers**, add yourself (up to six people), **Save protection rules**. With one maintainer, leave **Prevent self-review** off, or you cannot approve your own run. A second reviewer is better.
3. Under **Deployment branches and tags**, choose selected branches and tags, **Add deployment branch or tag rule**, ref type **Tag**, pattern `v*`, **Add rule**.
4. Under **Environment secrets**, **Add secret**, name exactly `NUGET_API_KEY`, paste the key you create in 11.3, **Add secret**.

### 11.3 Create the NuGet API key (you do this on nuget.org)

1. Sign in to nuget.org. Select your user name (top right), then **API Keys**.
2. **Create**. Name it, for example, `sinew-release`.
3. Select scope **Push** and the option to push new packages and package versions (needed because the IDs do not exist yet; the docs list the three scopes as "push new packages and package versions", "push only new package versions", "unlist").
4. Under **Select Packages**, use **Glob Pattern**. The documentation example uses `*`; I recommend `Sinew*` so the key cannot touch other packages. I did not test that a glob covers an ID that does not exist yet; the Microsoft page says it does ("applies to new packages matching the glob pattern").
5. Set an expiry (365 days is the usual maximum). **Create**, then **Copy**. The key cannot be shown again.
6. Paste it into the `nuget` environment secret (11.2, step 4). Put a reminder to renew it; nuget.org emails ten days before expiry.

I am not sure of the current state of nuget.org "trusted publishing" (a keyless alternative). The workflow does not use it. Check the NuGet documentation before changing the workflow.

### 11.4 Reserve the package ID prefix

Why: after a reservation, nuget.org rejects packages with the prefix from other owners, and shows a reserved-prefix mark. Without it, someone can publish `Sinew.Something` first.

1. Create the nuget.org account that will own the packages (an organisation account is better than a personal one if you want others to push later).
2. Check nuget.org search for existing `Sinew` and `Sinew.*` packages first. I did not check. If another owner already has the plain `Sinew` ID, the core package name needs a decision before anything else.
3. Email `account@nuget.org` with the owner display name on nuget.org and the prefix you want (`Sinew.`). That is the documented process.
4. The team reviews it against criteria (the prefix identifies the owner; not generic; not shorter than four characters). Expect questions to confirm your identity.
5. The documented best practices for reserved prefixes: consistent author, a licence expression (not `licenseUrl`), embedded icon. `build/Packaging.props` sets `Authors` to "Sinew contributors", which is not an account name; check it fits.

Reserve before the first push. Reservation does not need the release to exist.

### 11.5 First release candidate run through `release.yml`

Order matters, because the workflow has never run and the attestation and SBOM steps are untested.

1. Finish items 1 to 10. Merge to the release branch (decide `main` or `develop`, item 8).
2. Do 11.1 to 11.4.
3. From a clean clone on the release commit: `dotnet build Sinew.slnx -c Release` and `dotnet test --solution Sinew.slnx -c Release`.
4. Create the tag locally and push only that tag: `git tag v1.0.0-rc.1`, `git push origin v1.0.0-rc.1`. MinVer takes the version from the tag.
5. Watch **Actions**, workflow **Release**. The `test` job builds, packs, runs package checks, makes the SBOM. `attest` writes provenance. `publish` waits for your approval in the `nuget` environment.
6. Before approving, download the `packages` artifact and look at the package list and versions.
7. Approve. Then check nuget.org (indexing takes a while) and the GitHub release.
8. Verify: `gh attestation verify Sinew.<version>.nupkg --repo thomas-tran/sinew` on the file from the GitHub release (the nuget.org copy carries nuget.org's signature and does not verify), and `dotnet nuget verify` on a package downloaded from nuget.org.

What can fail, and I cannot say in advance: the SBOM tool needs .NET 8 on the runner; `attest` needs the repository to support attestations (a private repository may need a paid plan; I did not check); nuget.org may reject the 64-character commit in the `repository` element of the nuspec (the repository uses SHA-256 object IDs; `stages.md` line 597 lists this as unverified, and SourceLink is off for the same reason); `--skip-duplicate` with `.snupkg` was never run. Use a prerelease tag so a failed first run costs nothing. A published version can be unlisted but never deleted from nuget.org, so do not let the first real push be `v1.0.0`.

### 11.6 Register the pinned benchmark runner (benchmarks and the 24-hour soak)

State: no workflow uses a self-hosted runner. `ci.yml` has a `benchmarks-smoke` job that only runs every case once (`--job dry`, no timings). `benchmarks/baselines/README.md` is the only file in that folder. There is no soak workflow; `nightly.yml` runs the normal test suite. Gate 4 and gate 6 in `v1-plan.md` need a quiet fixed machine. So two things are missing: the machine, and the workflows. Registering the runner is yours; writing the workflows is code work that can follow.

Steps for the runner (GitHub documents this under **Settings**, **Actions**, **Runners**, **New self-hosted runner**, which shows the exact download and `config` commands for your operating system and a one-time token):

1. Pick a machine that is not shared and stays on for 24 hours: a fixed Azure VM size or a spare box. Record the CPU, memory, OS and .NET SDK in the benchmark docs.
2. **Settings**, **Actions**, **Runners**, **New self-hosted runner**, choose the OS, run the commands it shows. Give the runner a label such as `sinew-bench`.
3. Run it as a service so it survives a reboot (the page shows how).
4. Security: a self-hosted runner executes workflow code on your machine. Never let a pull-request workflow target it (this repository already forbids `pull_request_target`; `WorkflowTests` checks). Use it only from a manually started or tag-triggered workflow on this repository.

Not sure: the exact label and group defaults, and whether you want an ephemeral runner. For a soak run, a persistent machine is needed and a fixed Azure VM is the simplest to rebuild.

### 11.7 An independent security and cryptography reviewer

The threat model and ADR M6 and M9 say no one outside the project has read them. The threat model ends with a list of what a reviewer should look at first (encryption AAD field list and nonce bound, quarantine authorization, string-built SQL in both stores, non-Entra caller mapping, release pipeline permissions, whether the contract allowlist is enough without signed envelopes).

Checklist:

1. Decide the scope: the six points above, plus `src/Sinew.Messaging/Encryption` and `src/Providers/Sinew.Messaging.KeyVault`.
2. Find a person or firm with .NET and applied cryptography experience who has not worked on the code. I cannot name one.
3. Give them the repository, the threat model, ADR M6 and M9, and `docs/guide/security`. Tell them what is unverified (no real Key Vault, no live broker).
4. Agree a date and what you will publish. Record findings as issues or in a new section of the threat model.
5. Decide now if 1.0 waits for the review or ships with the sentence "no independent review". My recommendation: if the encryption feature is promoted in the release notes, wait for at least the cryptography part; otherwise ship and say so plainly.

Outcome (2026-12-10): the owner counts the outside reviews of that day as the review; see section 12.

### 11.8 Optional runs against real Azure

Nothing has run against a real Service Bus namespace, Key Vault or Entra tenant. Only fakes, Azurite and the Service Bus emulator exist. If you supply a subscription, these are the runs worth doing, in this order, each with a note of the result in `stages.md`:

1. Service Bus: create a namespace (Standard or Premium; the emulator cannot show everything), run the transport tests and the soak. You create the namespace and assign an identity; I do not need and will not ask for credentials in files.
2. Key Vault: create a vault and an RSA key, give the running identity wrap and unwrap rights on that key, run `CreateWrappedKeyAsync` and a round trip. This is the largest unknown (ADR M9 lists the assumptions).
3. Entra: register an app, issue an app-only token to a test client, check `EntraAppOnly` accepts the listed application ID and denies another.

The exact portal clicks change often and I am not sure of them; use Microsoft's current quickstarts. If you skip these, the release notes must say they were not run.

**If any of item 11 is deferred.** Tag protection and the environment must exist before the first tag push. The prefix reservation can be late but exposes the names meanwhile. The benchmark runner and reviewer block gates 4, 5 and 6 and the threat-model gate, not the API freeze.

---

## 12. Outside review of 2026-12-10

An outside review of `1.0.0-rc.1.3` left four questions the code did not settle. The owner took the recommendation on each on 2026-12-10. The facts are in the [threat model](threat-model.md#decisions-for-10).

| Item | Decision | Why |
|---|---|---|
| A. Replay and discard on a consumer without a message store (F16) | Accept for 1.0; documented | Such handlers already tolerate a second run; event 214 records the disagreement; a store removes the window |
| B. The expiry of an encrypted message is not authenticated (F17) | Fix before 1.0: scheme version 2 binds the expiry; receivers read 1 and 2 | After 1.0 the same change needs a scheme version and a coordinated upgrade of a released fleet. `PayloadEncryption.CurrentVersion` changes from 1 to 2, the one public API change since `1.0.0-rc.1` that is not an addition |
| C. A repeated HTTP idempotency key skips the access guard (F18) | Fix before 1.0: a replay runs the route's access steps first | Internal change, no public API |
| D. The `MarkSentAsync` and `ReleaseOutboxAsync` overloads that take message IDs | Keep for 1.0 | Removing them breaks stores written against `1.0.0-rc.1`. The row overloads default to them, so such a store keeps working, with the weakness the changelog describes, until it implements the row overloads. Revisit in 2.0 |

The same day the owner decided that the outside reviews of 2026-12-10 count as the independent review gate 3 asks for (item 11.7), so 1.0 does not wait for another reviewer. There were three: a security review of the threat model and the code at `d70d947`, a docs review, and a review of the outbox store. The security review called itself a source review and said the plan still asked for a human sign-off; the owner accepts it in place of one. It was not a dedicated cryptography review.

The owner also decided that the docs review of that day counts as the read by someone who has not read the design that gate 8 asks for. It read getting started, the HTTP, quarantine, encryption, Key Vault and idempotency guides and the threat model, not every page. Gate 8 stays open for a real try of the MassTransit and Mediator.Net migration guides, which that review also asked for. Later that day each guide was tried once on an open-source project (an order saga on MassTransit, a chat service with 86 handlers on Mediator.Net); the guides were corrected with what the trials found. That is not a production application; on 2026-12-11 the owner decided it closes the gate.

---

## 13. RabbitMQ in 1.0

Adopters asked for a RabbitMQ transport, and the owner added it to the 1.0 scope on 2026-12-10, reversing the earlier recommendation to leave it until after 1.0. The earlier recommendation was about risk: a transport built late has a short verification period. The owner accepted that and asked for production readiness: RabbitMQ and PostgreSQL. PostgreSQL was already in 1.0 (`Sinew.Store.PostgreSql` and the EF Core store, both tested against a PostgreSQL container).

| Item | Decision | Why |
|---|---|---|
| Scope | One package, `Sinew.Transport.RabbitMq`; AMQP 0-9-1 through `RabbitMQ.Client` | The client is the first-party one and the only maintained .NET client |
| Topology default | `CreateMissing`, unlike Service Bus (`Existing`) | An AMQP application usually declares its own queues, and a queue with other arguments is refused rather than changed. `Existing` is there for a platform-managed broker |
| Retries | TTL queues, not the delayed-message plugin | The plugin is not on every broker, and not on managed ones |
| Ordering | Single active consumer per queue | Matches what the conformance kit asks for and what RabbitMQ does natively |
| AOT | Not claimed | Not tried; `AotClaimTests` lists the package as not claiming |
| Release | A new release candidate before 1.0 | The package and its API have never been on nuget.org; its baseline for package validation stays empty until then |
| What is not covered | A cluster, failover, TLS, throughput, and sharing a broker with another framework's exchanges | Stated on the guide page and in [ADR M17](../adr/M17-rabbitmq-transport.md) |

## Summary table

| # | Item | Recommended option | Effort | Blocks the freeze | Blocks the release | Status |
|---|---|---|---|---|---|---|
| 1.1 | A2, A3, A4 internal; A7 hide; A1, A5, A8 keep; A6 narrow | Internal for the three, ctor-hide for Azure types | S to M | Yes | Yes | Accepted 2026-12-07. Wording: Done (A1 and A5 corrected in the review). Code: Done (A2, A3, A4, A6, A7). Pre-freeze pass 2026-12-08: one more constructor hidden (`SagaNotFoundContext`), findings F1 to F11 in the review; `Unshipped` files moved to `Shipped` on `wt/api-freeze` |
| 1.3 | `byte[]` to `ReadOnlyMemory<byte>` (B1) | Convert now | M to L | Yes | Yes | Accepted 2026-12-07. Code: Done (record members only; see 1.3). The four method signatures that still take `byte[]` stay: decided 2026-12-08 ([public API review, section G](public-api-review.md)) |
| 1.2 | Positional records (B2), options (B3, B4) | Keep, add the init-only rule | S | Yes (rule) | No | Accepted 2026-12-07. Wording: Done (ADR [P1](../adr/P1-public-api-shape-rules-for-1-0.md), decision 1, branch `wt/behaviour`) |
| 1.4 | SPI package split (A9) | Keep, document, additive rule | S | Yes | No | Accepted 2026-12-07. Wording: Done (SPI section on the store contract page and ADR P1, decision 2, branch `wt/behaviour`) |
| 1.5 | Third-party types (C) | Accept, add the major-version rule | S | Yes | No | Accepted 2026-12-07. Wording: Done (rule added to SUPPORT.md) |
| 1.6 | Renames D1, D2 | Rename to `SenderDescriptor`, `ITransportSender` | M | Yes | Yes | Accepted 2026-12-07. Wording: Done (D1 corrected in the review). Rename code: Done. D3 and D4 doc lines: Done (`from-mediatr.md`, `packages.md`, branch `wt/behaviour`) |
| 2 | Quarantine auth and tenancy | Operator-only, add `Tenant` filter | S to M | Yes (decision) | No | Accepted 2026-12-07. Wording: Done (guide marks unbuilt parts, F1 row). `Tenant` filter code: Done (`QuarantineQuery.Tenant` in the in-memory, PostgreSQL and EF Core stores, conformance case `Quarantine_list_filters_by_tenant`, branch `wt/behaviour`) |
| 3 | Unreadable outbox row | Fail loudly plus per-shard isolation; quarantine later | S to M | No | Yes (docs are wrong) | Accepted 2026-12-07. Wording: Done (failure matrix). Per-shard isolation code and runbook: Done (relay isolates the shard, log 102, `sinew.relay.shard.failures`, `sinew.relay.shards.failing`, [runbook](../guide/operations/outbox-runbook.md), branch `wt/behaviour`). Outbox quarantine (option C, opt-in, no schema change): built 2026-12-23, see [ADR M18](../adr/M18-outbox-quarantine.md), not yet reviewed |
| 4 | Clock skew | Document, add a skew probe | S, then M | No | No | Accepted 2026-12-07. Wording: Done (tolerance documented). Probe deferred to 1.1, built 2026-12-23 |
| 5 | Replay after inbox window | Keep the inbox; fix in the transaction later | S | No | No | Accepted 2026-12-07. Wording: Done (replay paragraph in the quarantine guide) |
| 6 | M9 sub-decisions | `VerifyOnStartup` on; no re-wrap, no `TokenCredential`; keep names | S | Yes (default) | No | Accepted 2026-12-07. Wording: Done (Accepted status everywhere, M9 AOT text). `VerifyOnStartup` code and guide text: Done (default `true`, ADR M9 section 8 and owner answers, key-vault guide, branch `wt/behaviour`) |
| 7 | Licence exceptions | Accept, reword the rule | S | No | Yes (gate 3) | Accepted 2026-12-07. Wording: Done, including `engineering-standards.md` (2026-12-09) |
| 8 | SUPPORT.md | Keep 12 months, reword | S | No | Yes (gate 10) | Accepted 2026-12-07. Done |
| 9 | F7, F9, F2 documented; F3 limit added | Fix F3, document the rest | S | Yes (F3, F2 default) | Yes | Accepted 2026-12-07. F2, F7, F9 wording: Done. F9 build notice: Done (stderr line before a project build, help text, branch `wt/behaviour`). F3 limit: Done (`EnvelopeLimits`, merged earlier) |
| 10 | AOT claims | Claim the verified set; drop Validation's claim | S | No | Yes | Accepted 2026-12-07. Wording: Done. Removing the Validation property: Done (`IsAotCompatible` false, no `aot` tag, `AotClaimTests` lists it as not claiming, branch `wt/behaviour`) |
| 11 | Release mechanics | Do 11.1 to 11.4 before any tag; rc first | S each, L for reviewer and soak | No | Yes | Accepted 2026-12-07. Owner action. Tag-on-branch check in `release.yml`: Done (`RELEASE_BRANCH`, `develop` until the owner names the release branch, branch `wt/behaviour`) |
| 12 | Outside review of 2026-12-10: A, B, C, D | A accept; B and C fix; D keep | S to M | No | Yes (B, C) | Accepted 2026-12-10. B: Done (scheme version 2). C: Done (`IAccessCheck`). A and D: Done (documented) |
| 13 | Gate 3 reviewer (11.7) | The reviews of 2026-12-10 count | S | No | Yes (gate 3) | Accepted 2026-12-10. Wording: Done |
| 14 | Gate 8 reader who has not read the design | The docs review of 2026-12-10 counts | S | No | Yes (gate 8) | Accepted 2026-12-10. Wording: Done. The migration guides were tried once each on open-source projects; the owner decided on 2026-12-11 that this closes the gate |
| 15 | RabbitMQ in 1.0 | Build `Sinew.Transport.RabbitMq` for 1.0; ship it in a new release candidate first | L | No | Yes (adopters asked for it) | Accepted 2026-12-10. Built; see section 13 |

## Where this page contradicts other pages

These are facts I found that differ from existing text. I did not change those files.

Status 2026-12-07 (branch `wt/doc-claims`): the wording of items 1 to 11 below is corrected in the files named. Item 1 and 2 in `public-api-review.md`; item 3 in `public-api-review.md` (D1 and the counts); item 4 in `failure-behaviour.md`; item 5 in the threat model (F2) and the HTTP guide; item 6 in `stages.md`, `roadmap.md`, `v1-plan.md`, the key-vault guide and ADR M9; item 7 in `choosing.md` and the architecture copies; item 8 (Validation) in `stages.md`, with the project-file change still pending; item 9 in `stages.md`; item 10 in `SECURITY.md` and `SUPPORT.md`; item 11 in the quarantine guide.

1. `public-api-review.md` A5 says no sample uses `SagaHost`. `samples/AspireShop/AspireShop.Notifications/OrderSagaService.cs` does.
2. `public-api-review.md` A1 does not mention that the engine type is in the documented validator pattern.
3. `public-api-review.md` D1 suggests `SubscriptionRoute`; the messaging type is the send side. Parameter counts for `OutgoingEnvelope` (13, not about 14) and `SettlementDecision` (5, not about 6) are slightly off.
4. `failure-behaviour.md` says an unreadable row holds back "the rows behind it in the same shard". By the code, with several shards the cycle stops at the failing shard.
5. Threat model F2 says other identity providers need a custom mapper. No public mapper exists in `Sinew.AspNetCore`.
6. ADR M9 says "Accepted" and that the package is `IsAotCompatible`; `stages.md`, `roadmap.md`, `v1-plan.md` and the key-vault guide say "Proposed", and the project file has no AOT property.
7. `docs/introduction/choosing.md` says "full Native AOT".
8. `Sinew.Validation` claims AOT and the `aot` tag without a run, and `AotClaimTests` does not list it.
9. `stages.md` line 609 says the action SHAs were not verified against the tags; line 673 says all pins matched on 2026-12-07.
10. `SECURITY.md` names `main` as the branch that receives fixes; work and doc links use `develop`.
11. The quarantine guide describes `Sinew.Quarantine.*` policies in a section that reads as if they exist; only its first paragraph says they are not built.

## What I did not verify

- No product code was run to write this page. Claims about the relay across shards (item 3), the effort counts (files and days), Npgsql and SQL Server behaviour with `ReadOnlyMemory<byte>`, and package validation behaviour for moving members to a base class are from reading code and are not executed.
- DispatchR's upstream licence, Microsoft's support dates, nuget.org's current UI, GitHub tag-rule names, and whether `attest` works for your repository plan were not verified.
