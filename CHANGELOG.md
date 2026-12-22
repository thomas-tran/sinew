# Changelog

All notable changes to Sinew are recorded here, in the format of [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Versions follow [Semantic Versioning](https://semver.org/spec/v2.0.0.html); the rules for what counts as a breaking change are in [SUPPORT.md](SUPPORT.md).

The first release candidate, `1.0.0-rc.1`, was published to NuGet on 2026-12-09. Earlier builds (`0.0.0-preview.0.N`) were never pushed. What is built and what is not is tracked in [docs/engineering/stages.md](docs/engineering/stages.md); this file is a summary of it, not a replacement.

## [Unreleased]

### Added

- `SubscribeSagas(destination, consumer, sagas => ...)` runs sagas in the consumer host. The receiver is supervised, reported to the health check and drained like that of any subscription, and `QuarantineService` can replay a message a saga rejected. Before, a saga needed a hosted service written by hand.
- `MessagingHostOptions.RunRecurring` runs the recurring schedules in the consumer host. It is off by default, so an application that runs `RecurringScheduler.RunAsync` itself is not affected.
- The generator reports `SNW0017`, a warning, for an `[assembly: ApplyBehavior]` whose `Namespace` leaves the behavior only events. An event route has no behaviors, so the attribute was ignored with no diagnostic. A namespace that also holds commands or queries the behavior fits, a namespace with no messages and an attribute without a `Namespace` are not reported. The rule is new and a warning, so a build with warnings as errors may fail on a behavior that never ran.
- `UseEntityFrameworkCore<TContext>(store => store.ShareContextWithHandlers = true)` makes a `DbContext` injected into an `IEventHandler` or `IBatchHandler` of the consumer host the context of the message's transaction, so its writes commit or roll back with the inbox record. It is off by default: the injected context stays a separate one, whose writes are repeated when a delivery fails after the save. A store offers this through the new optional `IScopedStoreTransaction`.
- `TestHost.StartHostedServicesAsync()` starts the hosted services a test registered, so the consumer host of `UseHost()` runs in the test host. Disposing the host stops them. Nothing starts without the call.
- `UseSharedInMemoryTransport(transport)` registers one `InMemoryTransport` with several service providers, so services in one test or process share a broker.
- `InMemoryTransport.WaitForSettlementAsync(match, timeout)` waits until a consumer has settled a message, instead of polling. A wait that times out lists what was settled. `SettledMessage.Source` is the queue a message came from.
- Routes mapped with `MapCommand` and `MapQuery` are in the OpenAPI document of an application that calls `AddOpenApi()` and `MapOpenApi()`: route and query parameters, the JSON body, the success and problem responses (415 is new in the metadata), the `Idempotency-Key` header of a `WithIdempotency()` route, and the route ID as the operation ID. Use `ExcludeFromDescription()` to keep a route out. No public API changed.

### Fixed

- `[assembly: ApplyBehavior]` skips a route that does not satisfy the behavior's constraints in three cases where the generated code did not compile: a `struct` constraint with a nullable value type such as `int?` (`CS0453`), an `unmanaged` constraint (`CS8377`), and a `new()` constraint with a type that has `required` members (`CS9040`). `[Use]` reports `SNW0012` for them. A generic handler with a `struct` constraint is no longer closed over a nullable value type. Base type and interface constraints on `TResult` have filtered routes since `1.0.0-rc.3`; the middleware and Mediator.Net pages said they did not.
- A project that sets `EmitCompilerGeneratedFiles` builds when a closed generic message has a very long name. The route's file was named after the whole message, and Windows refuses a file name over 255 characters, so the build failed with `CS0016`. A route file name over 120 characters is now cut and ends in a stable hash of the full name. Shorter names and the generated class names are unchanged.

### Security

- A batch subscription checks `[Access]` on its contract, once per batch, before the handler runs. Before, `SubscribeBatch` called `IBatchHandler<T>` with no access check, although a single delivery of the same event was checked (threat model F19). If a contract with a batch handler has an `[Access]` that excludes `Workload` callers, or a policy that denies the consumer, its batches are now denied and go to the failure policy. A contract without `[Access]` is not affected.

## [1.0.0] - 2026-12-14

The first stable release. It contains everything in `1.0.0-rc.1` to `1.0.0-rc.3` and one addition to the HTTP binding. From this version a 1.x release adds public API and removes none ([SUPPORT.md](SUPPORT.md)). The release candidates get no fixes; use `1.0.0`.

### Added

- The HTTP binding writes the `code` of a failure as a `code` extension of the problem details, for `Invalid`, `NotFound`, `Conflict` and `Shed` failures, so a client can branch on it without parsing `detail`. A denial and an unexpected error carry no code. The binding adds `invalid`, `idempotency-key-reused` and `idempotency-key-in-flight`. No public API changed.

## [1.0.0-rc.3] - 2026-12-13

This release fixes defects found after `1.0.0-rc.2` in the stores, the relay, the consumer, the Key Vault provider, the RabbitMQ transport and the HTTP binding, and adds one build warning (`SNW0016`). The public API is unchanged. Use it instead of `1.0.0-rc.2`.

### Changed

- Search discoverability: package tags add `mediatr`, `mediatr-alternative`, `event-driven`, `transactional-outbox`, `inbox`, `saga` and `native-aot`. The `Sinew` package description, the README, the NuGet readme and `llms.txt` say that Sinew is a MediatR alternative. The documentation site has a sitemap, a canonical address and social tags on every page, and structured data on the home page. A trademark policy is in `TRADEMARKS.md`.

### Fixed

- A stream that the caller abandons before the end is tagged `cancelled` in telemetry. Before, it was tagged `error` unless the cancellation token was set.
- A `DispatchFailedException` thrown by a validator, authorizer or policy is an expected failure, as it already was from a handler. Before, `TrySendAsync` reported it as an `unhandled-exception` error.
- `TestHost` services resolve `ILocalEventDelivery` and `IAccessCheck`. Before, `AddSinew` threw when `RecordingDispatcher` was registered. `TestCaller.WithDeadline` keeps the entry and the audited reason.
- The generator emits negative enum constants and distinct route names for identifiers that differ only by an underscore. It configures the `await foreach` of a generated stream route with `ConfigureAwait(false)`. It checks the result constraints and the argument order of a behavior, and reports a partial type once. `SNW0201` covers stream handlers and stream behaviors.
- `sinew manifest check` fails closed. An empty `--fail-on` is an error, and I/O errors, bad arguments and a malformed manifest exit with code 2. The tool no longer prints control characters from a server, URL credentials or option values.
- A request body without `Content-Length` (HTTP/2) is read. A request with no caller is denied before its body is read. The server no longer sends serializer error text to the client. An enum binds from a number and a `bool` in any case. Policies see the caller identity's name and role claim types.
- The quarantine endpoints write their own refusals as problems, read the actor from verified identities only, and accept status names only.
- `AddBehavior` of the MediatR compatibility package rejects an implementation type that does not implement the service type.
- The outbox relay holds a shard for one lease TTL after a store failure that leaves claimed rows, so per-key order survives. Shutdown releases rows best effort within 5 seconds, and a receiver whose stop times out is disposed.
- A propagated header cannot overwrite a `ce_*` attribute or `content-type`; staging refuses it. An envelope with a tenant or free-text value that breaks the ID rules, a duplicate attribute or trailing JSON data is refused and quarantined, not retried.
- The recurring scheduler no longer starves later schedules and retries its startup. A lease renewal is bounded, and one message's token no longer cancels a batch. A batch of one is tagged `duplicate` when it is one. The trace-context callbacks run once.
- A saga with a timeout needs its timeout handler at registration, a stored `null` state fails, and `SagaTimeout` and `SagaLate` are counted once. The in-memory saga transaction sees its own writes and no longer puts a correlation ID in a conflict message.
- On SQL Server, the EF Core store keeps an outbox row's sequence step until the transaction has committed, so a failed COMMIT and a retried save no longer leave a row without a sequence. It also clears the step for a pooled context and after a rollback.
- `EfCoreSchema.EnsureAsync` on PostgreSQL names the Sinew PostgreSQL store when the schema was created by it. Before, the script failed first with `column "stage_ordinal" does not exist`, because the other store's outbox has no such column. The check now runs before the script, and again after it.
- On SQL Server, the EF Core store no longer makes unrelated keys wait for each other. Recording an inbox entry, inserting a saga and quarantining a message locked a key range until the transaction ended, which is as long as the handler, so two consumer transactions for the same tenant and consumer, or two new sagas of one type, waited for each other even with different keys. Each now takes an application lock on a hash of its own key, so only the same key waits, and a retention delete next to a key being recorded no longer waits either. No schema change.
- The Key Vault key provider keeps one `CryptographyClient` per key version and reuses it, instead of building a new one for every unwrap that missed the cache. The client library is thread safe and meant to be reused, and a new client has to read the key from Key Vault before it can work. A client for one version never changes, so a rotation is not affected; wrapping a new key still builds a fresh client without a version. Not run against a real Key Vault.
- The PostgreSQL and EF Core stores no longer put a saga's correlation ID in the text of a version conflict, and `SagaNotFoundException` no longer puts it in its message. They name the length, as the other saga messages already did (threat model F6). A correlation ID can be a business identifier, and the consumer logs the exception text on every retry of a message that overtook its starter. The ID is still on the exception's `Key`.
- Settings that cannot work are refused when the service is configured, not left to hang or fail on the first message: a relay lease, poll interval or backoff that is not positive (`RelayOptions`); an idempotency window or concurrent wait that is not positive; a recurring tick that is not positive, a negative missed threshold or no schedules per tick; a negative saga conflict retry count or not-found window, fewer than one remembered message ID, and a saga `Timeout` or `Retention` that is not positive; a serializer `MaxPayloadBytes` or in-memory transport `MaxMessageBytes` below 1; and a negative `RetryBaseDelay` or `RetryMaxDelay` on a subscription or a hand-built consumer. A zero poll interval spun a loop, a zero concurrent wait answered every duplicate with `InProgress`, and a negative retry delay went to the transport as it was. Zero is still allowed where it means something (`RetryBaseDelay`, `MissedThreshold`, `ConflictRetries`, `NotFoundRetryWindow`). A configuration that used one of the refused values now throws `ArgumentOutOfRangeException` at startup. The reference page lists the enforced range of every setting, including the transport ones that already were checked.
- The generator reports `SNW0016`, a warning, for a validator, resource authorizer or hook whose message has no handler in the same project. A project registers these only on the routes it generates, and a route is generated where the handler is, so such a type was dropped with no diagnostic and a resource authorizer for a route in another project never ran. A message declared in the project with no handler at all is still `SNW0001` only, and an extension for a base type is not reported when a route here has that base type. The rule is new and a warning, so a build with warnings as errors may fail on code that was silently broken before.
- An ordered subscription no longer counts the times it sent a message back unhandled as delivery attempts. A message queued behind a failed one, or arriving while its key is held, is returned for the broker to redeliver, and the broker counts that as a delivery. `ExponentialRetry` and `MaxDeliveryAttempts` then rejected the message as `RetriesExhausted` after fewer handler attempts than the limit. The sink keeps a count of the messages it sent back, in memory for an hour, and the consumer is given the broker's count minus them, never below 1. Another instance or a restart sees the broker's full count, and a broker limit such as the Service Bus `MaxDeliveryCount` still counts every delivery.
- `AddSinewEntraAppOnly` no longer denies the users of an app that signs in through a cookie as well as taking bearer tokens. The ID token behind the cookie has no `scp`, `idtyp`, `azp` or `appid`, so the option took it for an application with no client claim and denied it (`no_client_id`). A token without `azp` or `appid` is not an Entra access token, so it is no longer app-only and keeps the ordinary mapping; a signed-in user stays a `User`. The `no_client_id` reason of `sinew.entra.app_only.denied` is gone, and report-only no longer names a call by its subject. A token that has a client claim is treated as before.
- A claim on the PostgreSQL stores (ADO.NET and EF Core) runs in a transaction. The claim is an `UPDATE ... RETURNING` that committed before the rows were read, so a row that could not be read, such as one without a sequence, stayed claimed until its claim expired. The throw now undoes the claim.
- `PurgeReceiptsAsync` on the PostgreSQL ADO store rejects a batch size below one, as `PurgeSagasAsync` does. `PostgreSqlStoreTransaction.DisposeAsync` closes the connection even if disposing the transaction throws.
- On SQL Server, the retention delete of sent outbox rows orders by `sent_at`, the order of its index, instead of `COALESCE(sent_at, due_at)`, which sorted every expired row to pick each batch. A batch of 1,000 rows among 200,000 expired ones took about 30 ms instead of about 200 ms on a developer machine.
- The PostgreSQL ADO store accepts a time with an offset. A message `DueAt`, a recurring schedule's first, next and fired times, and a saga's `CompletedAt` and `PurgeAfter` went to Npgsql as given, and Npgsql refuses any offset but zero, so a `DateTimeOffset` such as `+10:00` failed the call with an `ArgumentException`. They are converted to UTC first, as the EF Core store already did. The stored instant is the same.
- The EF Core PostgreSQL store takes the same schema-creation lock as the PostgreSQL ADO store. Before, the two used different keys, so `EnsureAsync` of both on one schema could run at the same time and leave a schema with both owner rows and one store's trigger. The second one now waits, finds the first one's owner row and refuses.
- The EF Core store on SQL Server works on a session with `NOCOUNT ON`. It decided by the affected-row count, which such a session does not report, so a first delivery was recorded as a duplicate and skipped, and saga, quarantine, lease and outbox settlements misread their result. The statements whose count matters now start with `SET NOCOUNT OFF;`, and the store conformance kit runs again on connections that have it on.
- The EF Core and PostgreSQL stores reject a saga purge batch size below one. The EF Core store makes no database call to settle an empty list and releases its scope when a dispose fails.
- RabbitMQ: a send or a new receiver that runs while the client is recovering the connection fails at once, as it should. Before, it disposed the recovering connection and replaced it, which ended every consumer on the transport without a fault. A connection is replaced only when the application closed it or it has been down for a minute, and the new one is opened before the old one is disposed. A receiver whose channel the application closed reports a fault, so the host replaces it.
- RabbitMQ: a sender accepts a queue that already exists, whatever its arguments. Before, the relay's sender declared the queue unordered and was refused when an ordered subscription had created it. An ordered subscription still has to start before the first send, or the queue has to exist with a single active consumer.
- RabbitMQ: a message whose timestamp, or timestamp header, is outside the range of a date is delivered. Before, it threw in the consumer callback and held a prefetch place until the channel closed.
- Docs: the configuration, HTTP, saga and workflow guides describe only what is built; the designs moved to `docs/design`. RabbitMQ and `Sinew.Interop` are named wherever the built transports and packages are listed, and the README example runs as written. The HTTP guide warns that a command mapped to `GET` can be forged cross-site, and says the failure code is not written to the response.

## [1.0.0-rc.2] - 2026-12-11

This release adds `Sinew.Transport.RabbitMq`, the 18th package, and fixes the security findings of the outside reviews of `1.0.0-rc.1.3`. Use it instead of `1.0.0-rc.1.3`.

### Security

- The expiry of an encrypted message is now authenticated. Before, it was not in the associated data, so whoever could rewrite broker headers could remove the expiry of a captured message and send it again after the inbox retention window, where only the expiry refuses it. Encryption scheme version 2 binds the expiry; senders write version 2 and receivers read versions 1 and 2, so messages staged by an earlier build are still read, with their expiry unbound. A version 2 message relabelled as version 1 fails authentication. `PayloadEncryption.CurrentVersion` is now 2. **A build before this one reads only version 1 and refuses version 2 as `InvalidEnvelope`: upgrade the services that receive an encrypted contract before the services that send it.**
- A repeated `Idempotency-Key` on an HTTP route answered with the stored response without Sinew's access check, so a caller whose access had been withdrawn could still fetch its earlier success within the receipt window. The endpoint now runs the route's access steps (caller, caller kinds, `[Access]` policy and any `IResourceAuthorizer`) before it sends a stored response, and answers with the denial when they refuse.

- The relay could mark an unsent outbox message as sent. It settled rows by message ID and fence, but a message ID is unique only within its tenant and fences are numbered per shard, so when two tenants staged the same caller-chosen message ID (`StageOptions.MessageId`), marking one tenant's row could mark the other's, which was then never sent. The relay now marks and releases the rows it claimed by their sequence, which is unique, through new `IMessageStore.MarkSentAsync` and `ReleaseOutboxAsync` overloads that take the claimed rows, and it fails the cycle if a store reports more rows marked than it gave. The overloads that take message IDs stay, for stores written against an earlier candidate; their default implementations forward to them, so such a store keeps the old weakness until it implements the new overloads. Conformance cases CK-S24 and CK-S25 check both cases. Message IDs that Sinew generates never collided this way.
- `Sinew.Validation` and every other package depend on `Microsoft.Extensions.*` 10.0.16 on `net10.0`, up from 10.0.15. `Microsoft.Extensions.Validation` before 10.0.16 has a denial-of-service advisory, GHSA-rqwp-67g9-2w53 (CVE-2026-136568). An application that uses `Sinew.Validation` 1.0.0-rc.1.3 or earlier should reference `Microsoft.Extensions.Validation` 10.0.16 itself until it moves to the next release. A release now stops before attestation, and the nightly run fails, when any dependency of the tagged commit, direct or transitive, has a known vulnerability on nuget.org, or when that check cannot reach the advisory data.
- A quarantine replay claims its record in the same transaction as the handler's work. Before, it checked the record, ran the handler and then resolved the record without checking that the resolve succeeded, so a discard in between left the record `Discarded` after the handler ran and the replay still reported `Handled`. Now a discard or second replay that comes first makes the replay return `NotActive` without running the handler, and one that comes while it runs does not resolve the record. A consumer without a message store cannot claim this way; for it, a resolve that loses is logged.
- The quarantine endpoints check their authorization policy themselves as well. Before, `AllowAnonymous` on an enclosing route group made ASP.NET Core skip the policy and opened them to anonymous callers. Mapping them now also fails at startup when authorization is not registered.
- A refusal no longer repeats a value from the received message unless it is at most 100 characters of printable ASCII, so a sender cannot put a line break or a long value into logs, quarantine descriptions and the operator API through an unknown contract name, content type or envelope version.
- A message refused as over the receive limit is quarantined without its payload; its size is in the description. Before, the whole payload was copied into the store.
- The plain-properties profile (`Sinew.Interop`) checks the same header count and length limits as the CloudEvents profile before it reads a message (`PlainPropertiesOptions.Limits`).
- On Service Bus, a negative `sinew.redeliveries` property set by a sender no longer lowers the delivery count, and a very large one no longer overflows it.

### Added

- `Sinew.Transport.RabbitMq`, the 18th package: a RabbitMQ transport over AMQP 0-9-1. A destination is a durable (quorum by default) queue, or a fan-out exchange with a queue per consumer. Retries wait in TTL queues, rejected messages go to a `<queue>.dead` queue, an ordered subscription uses a single active consumer, and the topology can be created, checked or left alone (`RabbitMqTopologyMode`). It passes the transport conformance kit against a RabbitMQ 4.1.8 container, which also covered a cut connection and the outbox-to-consumer path. Not verified: a cluster, a managed broker, TLS and throughput. Native AOT is not claimed. See [ADR M17](docs/adr/M17-rabbitmq-transport.md).
- `QuarantineQuery.IncludeEnvelopeAndPayload`. The quarantine endpoints list with it off, so a listing of up to a thousand records reads no envelopes or payloads from the store.
- Quarantine conformance cases for a resolve held by an open transaction and for a listing without envelopes and payloads, and a recurring conformance case for listing due schedules by name.

### Changed

- A recurring schedule tick lists only the schedules the service defines, through a new `IRecurringTransaction.ListDueRecurringAsync` overload that takes the names and applies them before the limit. Before, removed schedules stayed due and, once there were `MaxSchedulesPerTick` of them, filled every tick so no schedule ran. A schedule whose occurrence fails to stage is now logged (event 307) and counted (`sinew.recurring.runs`, outcome `failed`), and the tick goes on with the others; before, the failure ended the tick. `TickAsync` no longer throws for one schedule's failure.
- The relay renews its shard lease before each destination's batch of a claim and stops the claim when the renewal fails, and it cancels a send that takes longer than half of `RelayOptions.LeaseTtl`, releasing its rows. Before, the lease was renewed once per cycle and a send had no time limit, so a slow broker could let the lease lapse while the relay kept sending, and another relay resent the same rows.
- The relay logs an error (event 104) when a sender reports failed batch indexes that are not every index from the first failure to the end, which means the broker accepted a message after one it refused and a key's order may be broken. `ITransportSender.SendBatchAsync` and `SendBatchException.FailedIndexes` now state this prefix rule, and the relay design states its ordering per destination and key.
- Docs: getting started is a package-first tutorial that starts from an empty folder and installs `Sinew` from nuget.org; building from source moved to its own page. The HTTP guide no longer promises OpenAPI request schemas or a decision cache that do not exist, the diagnostics and idempotency pages list only `sinew` commands that exist, and the access, encryption, Key Vault and threat-model pages state what the code enforces, including three open decisions for 1.0. The docs build now fails on a link to a `#fragment` that does not exist.
- The release workflow stops when nuget.org already has one of the versions built from another commit, before anything is attested and again before anything is pushed. It no longer pushes with `--skip-duplicate`: a package already there from the same commit is not pushed again, and any other duplicate fails the release. Before, re-running a release after moving its tag skipped those versions and left nuget.org and the GitHub release on different builds, as happened with `1.0.0-rc.1.3`.

- The docs say to check build provenance on the package files of the GitHub release. A package downloaded from nuget.org cannot pass `gh attestation verify`, because nuget.org adds its repository signature and so changes the file; the docs said to verify the downloaded package.

- The Aspire shop sample drops client spans that have no parent (the relay's and the receivers' polling), which had filled the dashboard's trace list with hundreds of one-span traces a minute, and a new test checks that one order is one trace across its services. No shipped code changed.
- The Native AOT check of the messaging packages runs the consumer host (`UseHost()` and `Subscribe(...)`) with the PostgreSQL store and with the Storage Queues transport, and CI publishes and runs the AOT samples for `net11.0` as well as `net10.0`. No shipped code changed.
- The Aspire shop sample builds on the released `1.0.0-rc.1.3` packages from nuget.org instead of the source projects.
- `sinew manifest`, `manifest check` and `explain` also read the routes of the assemblies a target references in its output folder. Each project records only its own routes, so before, a manifest of a modular monolith's host missed every route in its module projects, and `manifest check` did not see a widening there. Giving the host is now enough; a host with no handlers of its own no longer fails with "has no Sinew routes". An assembly reached from several targets is read once. The assemblies read are listed on standard error. Regenerate a committed manifest of a host with module projects: it now holds their routes.
- `sinew manifest`, `manifest check` and `explain` stop with both paths when two targets reach different builds of one assembly name. Before, the first one read was kept and the other's routes were left out of the manifest without a word.
- `sinew manifest check` fails on any difference by default (`--fail-on any`), not only on widening and narrowing. Before, a new internal route or a removed validator or behavior passed and left the committed manifest stale. Pass `--fail-on widening,narrowing` for the old behaviour.

### Fixed

- On SQL Server, concurrent outbox claims on one shard could all come back empty while due rows were free. The optimizer could compile the claim to scan the table and sort instead of seeking the `outbox_ready` index, and a claim on that plan keeps update locks on rows it read but did not take. With `READPAST`, a claim on the seek plan skipped those rows, and a claim on the scan plan skipped the index keys a seek held. The claim now always seeks `outbox_ready`. A relay claims again on its next poll, so rows were delayed rather than lost, and only while two claimers shared a shard, as in a lease takeover. The conformance case for concurrent claimers caught it in CI.

## [1.0.0-rc.1.3] - 2026-12-10

No change to the public API or to behaviour since `1.0.0-rc.1.2`. This release replaces `1.0.0-rc.1.1` and `1.0.0-rc.1.2`, and neither of them reached nuget.org in full: of the seventeen packages, rc.1.1 has twelve and rc.1.2 has three (`Sinew.Abstractions`, `Sinew.Store.EntityFrameworkCore` and `Sinew.Transport.AzureFunctions`). Use `1.0.0-rc.1.3`.

Sixteen of the seventeen packages on nuget.org were built from commit `237b444`, before the tag moved to `050909f`; only `Sinew.Compat.MediatR` is from `050909f`. The GitHub release files and their attestation are from `050909f`, so these sixteen nuget.org packages match no attestation. Their source is the same at both commits: only the MediatR project file changed.

### Fixed

- `Sinew.Compat.MediatR` contained `README.md` twice (its own and the shared one), and nuget.org refuses such a package with "duplicated files in the same folder". That refusal is why `1.0.0-rc.1.1` and `1.0.0-rc.1.2` reached nuget.org only in part: one push of all packages stopped at it. A new check fails the build for any package that holds a file twice.

### Changed

- The release workflow pushes each package to nuget.org on its own and reports every package that nuget.org refuses, with the reason, in the log and as an annotation. Before, one push of all packages stopped at the first refusal and left the rest unpushed.
- Two test fixes: the Storage Queues tests that share the `shop-orders` queue run one after another, and the Aspire quarantine tests take only the record their own order created. Neither is shipped code.

## [1.0.0-rc.1.2] - 2026-12-09

This release replaces `1.0.0-rc.1.1`, which reached nuget.org only in part: twelve of the seventeen packages were published, and the other five (`Sinew.Abstractions`, `Sinew.AspNetCore`, `Sinew.Compat.MediatR`, `Sinew.Store.EntityFrameworkCore`, `Sinew.Transport.AzureStorageQueues`) were not, so the published `Sinew` and `Sinew.Messaging` at that version could not be restored. Use `1.0.0-rc.1.2`. The public API only grows: nothing that rc.1 shipped is removed or changed.

### Added

- **Quarantine from a terminal.** `MapSinewQuarantine(policy)` in `Sinew.AspNetCore` maps list, read, replay and discard endpoints for the messages a service parked, and `sinew quarantine list|show|replay|discard` calls them. The policy is required, the actor is the caller's `sub`, the token comes only from an environment variable, and replay runs inside the service. See [ADR M16](docs/adr/M16-quarantine-operator-endpoints-and-cli.md) and the [quarantine guide](docs/guide/durability/quarantine.md). The public API only grows.
- Documentation: migration guides for MassTransit and Mediator.Net. Every Sinew sample in them is compiled; what they say about the other frameworks comes from those frameworks' public documentation.
- Documentation: a use case, refunds with an AI assistant. A support assistant may read a refund case, only an approved person may approve it, and a change that lets agents approve fails the manifest check. The sample and its tests are in `samples/DocSamples/Refunds.cs` and `tests/DocSamples.Tests/RefundsTests.cs`.

### Changed

- The Aspire shop sample maps `MapSinewQuarantine` instead of its own quarantine endpoints, and the `samples/ShopApi` Native AOT check calls them. The list answers active records by default.

## [1.0.0-rc.1.1] - 2026-12-09

No change to the public API or to behaviour. Packaging and documentation only.

### Changed

- The packages carry their own Markdown-only readme. nuget.org showed the HTML tags of the repository README as text on the rc.1 package pages.
- Package validation now compares every package with `1.0.0-rc.1` (`SinewApiBaselineVersion`), so a pack fails if it removes or changes a public API that rc.1 shipped.
- The GitHub release takes its description from `release-notes/<tag>.md` when the file exists, and a tag with a hyphen is marked as a pre-release.
- CI installs exact .NET SDK versions (10.0.405 and 11.0.101) and the lock files match them. The December SDK release had broken locked restore in every job.
- README and documentation describe 1.0.0-rc.1 as published, introduce Sinew before showing how to use it, and link the documentation site.

## [1.0.0-rc.1] - 2026-12-09

### Added

- **Dispatch core** (`Sinew`, `Sinew.Abstractions`): commands, queries and events through `IDispatcher`, a generated pipeline per message (admission, access guard, validation, resource authorizer, behaviors, hooks), parallel and sequential event publishing, `DispatchResult<T>` for expected failures, telemetry. The local path with no behaviors allocates nothing (allocation gate, Release only).
- **Source generator and analyzers** (`Sinew.Generators`, `Sinew.Analyzers`): handler discovery, routes, module registration, handler lifetimes, open-generic handlers, diagnostics `SNW0001` to `SNW0009`, `SNW0011`, `SNW0012` and `SNW0201`, and a code fix that writes a handler stub.
- **Access control**: caller kinds, `[Access]` policies, fail-closed defaults (a missing caller, kind, evaluator or route denies), resource authorizers, and `Sinew.AspNetCore` entry adapters including an Entra app-only option.
- **Route manifest and CLI** (`Sinew.Tool`, `dotnet sinew`): `manifest`, `manifest check` against a committed baseline, and `explain`. CI compares the `GettingStarted` sample with its baseline.
- **Messaging core** (`Sinew.Messaging`): CloudEvents-based envelope (version 1, golden-file tested), contract registry with an allowlist, transactional outbox and relay with commit-order sequencing, consumer host with inbox deduplication, error policies and failure hooks, store-backed quarantine and replay, scheduling and recurring schedules, idempotency receipts, lightweight sagas, batch processing, ordered consumption per key, retention jobs, receiver supervision, health checks, direct publish, and string message, correlation and causation IDs with a business key.
- **Wire profiles and interop** (`Sinew.Interop`): the plain-properties profile for brokers shared with other systems, and an acceptance suite that loads recordings an adopter supplies. The fixtures shipped with it are synthetic; no recording from a real system has been run.
- **Stores**: in-memory, PostgreSQL (`Sinew.Store.PostgreSql`, Npgsql) and EF Core (`Sinew.Store.EntityFrameworkCore`, SQL Server and PostgreSQL providers, joins the application's `DbContext` transaction).
- **Transports**: in-memory, Azure Service Bus (including existing-topology mode), the Azure Functions Service Bus trigger adapter, and Azure Storage Queues.
- **Message-body encryption**: AES-256-GCM with associated data that binds message ID, contract, version, tenant and key ID; configuration and static key providers; an Azure Key Vault provider (`Sinew.Messaging.KeyVault`) with a bounded unwrapped-key cache.
- **Observability**: `sinew.*` metrics, activities with W3C trace context in the envelope, messaging gauges, and low-cardinality tags (listed in `docs/reference/metrics.md`).
- **Testing kit**: `Sinew.Testing` (`TestHost`, `FakeDispatcher`) and `Sinew.Testing.Conformance`, the store and transport conformance suites every adapter runs.
- **MediatR compatibility** (`Sinew.Compat.MediatR`): requests, handlers, `ISender` and notification publisher selection, for migration. Not full MediatR parity; the page lists what is missing.
- **Repository and release engineering**: package lock files with locked restore in CI, actions pinned to commit SHAs with read-only default tokens, a reproducible-build check (two clean packs compared), package content and metadata tests, a consumer smoke test from the packed packages, Native AOT and trimmed publishes of the samples, CodeQL, dependency review, and a licence check of every dependency (`build/licence-allowlist.json` records the exceptions).
- **Release pipeline**: the release workflow writes an SPDX SBOM and a build provenance attestation (GitHub artifact attestations, keyless) for the packages and the SBOM. The tag-triggered run has never happened (attestation, the `nuget` approval and the push are unexercised); a manual dry run on commit a15a3dc passed on 2026-12-08. It can be started by hand as a dry run (build, tests, packages, package checks, SBOM) that cannot attest or publish.
- **Documentation**: a version label and the build commit in the site navigation and footer, guides, design pages, ADRs M1 to M14 and P1 (public API shape rules), compiled samples, a threat model ([docs/engineering/threat-model.md](docs/engineering/threat-model.md)), a public API review aid, and this changelog and support policy.

### Changed

- **Schema scripts** (`Sinew.Store.PostgreSql`, `Sinew.Store.EntityFrameworkCore`): the DDL moved from C# raw strings to embedded `.sql` resources ([ADR M15](docs/adr/M15-sql-assets.md)). `PostgreSqlSchema.Script` and `EfCoreSchema.Script` return the same text and keep their signatures. The rendered scripts for the default schema are committed in `scripts/sql`, checked by a drift test and attached to releases. The EF Core scripts gained the guarded quarantine `ALTER` statements, the dialects validate the schema name themselves, and each store stamps an owner row in `schema_version` and refuses a schema that holds the other PostgreSQL store's row. `docs/design/message-store-schema.md` was rewritten to match the shipped DDL.
- **Quarantine** (`QuarantineQuery.Tenant`): an optional filter that narrows a listing to one tenant in the in-memory, PostgreSQL and EF Core stores (`null` lists every tenant, the empty string selects entries without a tenant). `QuarantineService` stays an operator-only API with no authorization; the filter is not an access check.
- **Key Vault provider**: `KeyVaultKeyProviderOptions.VerifyOnStartup` now defaults to `true`, so a wrong key URI or a missing permission fails host start instead of the first message. Set it to `false` for a service that must start while Key Vault is unavailable.
- **Outbox relay**: an outbox row that cannot be prepared for sending (an unreadable envelope) now blocks only its own shard. The cycle no longer throws at the first failing shard, so the shards after it are served and the ones before it are not slowed. The failure is reported by log event 102, the counter `sinew.relay.shard.failures`, the gauge `sinew.relay.shards.failing` and an unhealthy relay check (`shards_failing`). Rows behind the bad one stay blocked so a key order never inverts. See the [runbook](docs/guide/operations/outbox-runbook.md).
- **`Sinew.Validation`** no longer claims Native AOT: `IsAotCompatible` is `false` and the `aot` package tag is gone, because no sample publishes it.
- **`dotnet sinew`** prints a one-line notice to standard error before it builds a project, and its help text says that a project target runs the project's build code (threat model F9).
- **Release workflow** stops unless the tagged commit is an ancestor of the release branch (`develop` until the owner names another).
- Documentation wording corrected before 1.0: Native AOT is claimed only for the verified packages, the licence rule allows test-only Microsoft tooling with a justification, the support window for a previous major is best effort, the fix branch is `develop`, and the quarantine guide marks the parts that are not built. New "Limits and security considerations" notes and a clock skew tolerance section state known limits.
- Public API shape fixed before the 1.0 freeze (decisions in [docs/engineering/v1-decisions.md](docs/engineering/v1-decisions.md)). Nothing was released, so none of this is a break for a published version:
  - `BackoffPolicy`, `SagaTimeout` and `JsonContractCodec<T>` are internal. `SagaContracts.TimeoutWireName` stays public and the wire shape is unchanged.
  - `SinewModuleAttribute` and `DispatchScope` are hidden from IntelliSense (`EditorBrowsable(Never)`); generated code still uses them.
  - The constructors of `AzureServiceBusTransport`, `AzureStorageQueuesTransport` and `ServiceBusTriggerAdapter` are internal. Use the registration methods (`UseAzureServiceBus`, `UseAzureStorageQueues`, `AddSinewServiceBusTrigger`). The constructors of `MessageConsumer`, `MessageSerializer`, `MessageStager` and `OutboxRelay` stay public.
  - `SagaNotFoundContext` has no public constructor; the saga host builds it.
  - API freeze prepared: the contents of every `PublicAPI.Unshipped.txt` moved to `PublicAPI.Shipped.txt` (265 types, 1891 members in 16 packages), so the analyzers enforce the surface from now on. This freezes the API for the 1.0 line only once the owner tags `v1.0.0-rc.1`; until that tag is published the lines can still move back. The package validation baseline is a switch (`SinewApiBaselineVersion` in `build/Packaging.props`), empty until a version is published ([release mechanics](docs/engineering/release-mechanics.md)). The `byte[]` parameters of `IReceiptTransaction`, `IDedupeStrategy` and `IdempotentExecutor` stay `byte[]` by decision ([public API review](docs/engineering/public-api-review.md), section G).
  - Byte members of `OutboxMessage`, `InboxEntry`, `SagaRecord`, `QuarantineEntry` and `SerializedMessage` are `ReadOnlyMemory<byte>` instead of `byte[]`, as is `OutgoingEnvelope.Payload` already. `ReceiptClaim.Result` and `IdempotencyResult.Result` are `ReadOnlyMemory<byte>?`. Store and transport authors read `.Span` or call `.ToArray()`; a `byte[]` still converts implicitly when you build one of these records.
  - `Sinew.Messaging.RouteDescriptor` is now `SenderDescriptor` and the transport SPI `ISender` is now `ITransportSender`, so neither collides with `Sinew.Infrastructure.RouteDescriptor` or `MediatR.ISender`. The dispatch route types keep their names.
- The outbox `sequence` is assigned at commit, so sequence order is commit order (ADR M2). Two transactions staging one ordering key can no longer invert.
- Envelope version 1 changed in place to use string IDs before any release; the PostgreSQL schema is at version 3 and older versions fail with a message telling you to drop the schema.
- Exception messages from the receipt and saga stores and from the saga host no longer include idempotency keys, receipt scopes or saga correlation IDs; they give lengths (threat model F6). `SagaConflictException.Key` still carries the key for code.
- The CloudEvents header parser refuses a message with more than 256 headers, a header name over 256 characters or a header value over 8192 characters (quarantined as `InvalidEnvelope`). `EnvelopeLimits` and `CloudEventsWireProfile.Create` change the limits (threat model F3).
- `MessageStoreHealthCheck` no longer attaches the caught exception to its result; it reports the exception type name and logs the exception (event 350). The constructor takes an optional `ILogger<MessageStoreHealthCheck>`.

### Not included

These are designed, documented as planned, and not built: Cosmos DB and DynamoDB stores, Kafka, RabbitMQ and cloud-provider transports other than Azure Service Bus and Storage Queues, a claim-check blob store, `[PersonalData]` classification and redaction, AWS KMS and Google Cloud KMS providers, a monitoring UI, SourceLink, author-signed packages (see [SUPPORT.md](SUPPORT.md)), and any benchmark or soak figure for messaging.

### Security

- No independent security review has been done. The threat model lists what a reviewer should look at first.
- Packages are not author-signed. nuget.org signs each package it hosts with a repository signature; the release workflow also attests build provenance, so a consumer can run `gh attestation verify`.

[Unreleased]: https://github.com/thomas-tran/sinew/compare/v1.0.0-rc.2...develop
[1.0.0-rc.2]: https://github.com/thomas-tran/sinew/compare/v1.0.0-rc.1.3...v1.0.0-rc.2
[1.0.0-rc.1.3]: https://github.com/thomas-tran/sinew/compare/v1.0.0-rc.1.2...v1.0.0-rc.1.3
[1.0.0-rc.1.2]: https://github.com/thomas-tran/sinew/compare/v1.0.0-rc.1.1...v1.0.0-rc.1.2
[1.0.0-rc.1.1]: https://github.com/thomas-tran/sinew/compare/v1.0.0-rc.1...v1.0.0-rc.1.1
[1.0.0-rc.1]: https://github.com/thomas-tran/sinew/releases/tag/v1.0.0-rc.1
