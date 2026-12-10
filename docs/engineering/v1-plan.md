# Version 1.0 plan

This page defines what "production ready" means for Sinew 1.0, what is built first and why, and the gates that must pass before a 1.0 tag. It refines the [roadmap](roadmap.md) and uses the [feature-parity matrix](feature-parity.md) for the adoption argument.

Status on 2026-12-10: milestones M1 to M4 are done, and `1.0.0-rc.1` and `1.0.0-rc.1.3` are on NuGet as pre-releases with all 17 packages (`1.0.0-rc.1.1` has 12 and `1.0.0-rc.1.2` has 3; do not use them). Benchmarks, the soak run and a real-Azure run are deferred until after 1.0. The quarantine commands are built ([ADR M16](../adr/M16-quarantine-operator-endpoints-and-cli.md)). Left for 1.0: milestone M5 and the release gates below that are not marked done.

## What 1.0 promises

A team can run Sinew in production for in-process dispatch and for durable messaging on one cloud, with a public API that will not break until 2.0, and with the failure behaviour documented and tested.

Concretely, 1.0 contains:

| Area | In 1.0 | Not in 1.0 |
|---|---|---|
| Dispatch | Everything built today, plus handler lifetimes and open-generic handlers | MediatR features outside the compatibility list in the docs |
| Messaging core | Dispatcher-to-outbox, consumer host, error policies with quarantine and replay, scheduling, idempotency, ordering fix, traces and health checks | Saga state machines and routing slips |
| Requested features | Batch processing, partitioned sequential messaging, message-body encryption | Compliance certification (Sinew supplies the control; the operator supplies key custody and policy) |
| Transport | In-memory, **Azure Service Bus** (with existing-topology mode), **Azure Storage Queues**, **Azure Functions trigger adapter** | Kafka, RabbitMQ, AWS, Google (after 1.0) |
| Store | In-memory, **PostgreSQL** (ADO.NET), **EF Core** (stages messages in the application's `DbContext` transaction; SQL Server and PostgreSQL through their EF providers) | Cosmos DB, DynamoDB, a dedicated ADO.NET SQL Server store |
| Security | Caller identity and access (built), encryption with a pluggable key provider, Key Vault provider | Entra ID caller identity beyond the HTTP adapter |
| Operations | OpenTelemetry traces and metrics, health checks, CLI for manifest, quarantine and replay | Monitoring UI |
| Docs and samples | Rewritten, plain-language guides, migration guides, decision pages, **end-to-end e-commerce sample on .NET Aspire** | Ebook (follows 1.0) |

Why EF Core is in 1.0: most .NET teams write their data access with EF Core, and the outbox only works if the message is saved in the same transaction as the business change. Without an EF Core integration those teams would have to leave their `DbContext` to use Sinew. It is Microsoft first-party and MIT, and one store covers SQL Server and PostgreSQL. The EF Core store is the SQL Server route in 1.0: rc.1 shipped without a dedicated ADO.NET SQL Server store, which moves after 1.0 unless benchmarks show EF Core's overhead matters on the relay path.

Why one broker and the stores above: "production ready" needs a real broker and stores that the Microsoft-centred users the delivery order targets already run. Azure Service Bus and Azure SQL (through EF Core) follow the delivery order set on 2026-12-06. PostgreSQL is already built and tested. Everything else in the matrix is decided after 1.0 so that 1.0 is small enough to verify properly.

## Adoption beside an existing messaging system

Requirements brief SG-01 to SG-16, decided 2026-12-06: see [interop-adoption.md](interop-adoption.md) for the per-gap verdicts. Summary of what it adds to 1.0, in build order, placed before batching and partitioning because it changes public types that freeze at 1.0:

1. String message ID, opaque correlation ID, business key, wire profiles (CloudEvents default, configurable plain-properties profile in a new `Sinew.Interop` package), contract key from properties, body rules (SG-01 to SG-05).
2. Consumer lifecycle: store-less consumer, `OnSucceeded` and `OnFailed` hooks before settlement, pluggable failure policy (exponential, broker-managed, custom), settlement with description and properties (SG-08 to SG-11, merged with roadmap 0.2 and 0.3).
3. Service Bus existing-topology mode and the Azure Functions isolated-worker trigger adapter (SG-06, SG-07), then direct publish, telemetry tags and the Entra app-only option (SG-12 to SG-14).

All three are built and shipped in rc.1, so nothing was cut. After 1.0: blob claim-check store and `[PersonalData]` marking.

## Why Azure Storage Queues is in 1.0

Decision requested by the product owner on 2026-12-06; this is the reasoning.

**For.**
- **It is the cheap, simple Azure queue.** Many Azure teams use it for background work because it costs a fraction of Service Bus and has no namespace to size. A lightweight Sinew profile on Azure needs a transport that matches that.
- **Azure Functions and Container Apps scale on it** out of the box, so it is the usual first queue for those hosts.
- **Competitors have it.** Wolverine, NServiceBus and Rebus list a Storage Queues transport, so its absence would show up in the comparison table.
- **It is verifiable in CI with no Azure account.** Azurite, the Microsoft storage emulator (MIT), starts in a container in seconds. The Service Bus emulator needs more setup. A second transport that passes the same conformance kit also tests whether the transport interface is really broker-neutral, before Service Bus is built on it.
- **Low cost.** The client library `Azure.Storage.Queues` is Microsoft first-party and MIT, and the work is one adapter against an interface that already exists.

**Against, and how it is handled.**
- **Limited features.** There are no topics, no ordering guarantee, no native duplicate detection, and no dead-letter queue; messages are limited to 64 KB (about 48 KB after Base64 encoding). Sinew will not hide that. The transport declares what it lacks, the docs say so, and the consumer uses Sinew's own inbox for duplicates and quarantine (roadmap 0.3) once the dequeue count passes the retry limit. Large payloads use the claim-check design (planned).
- **Ordered processing per key is not supported on this transport** unless each partition has its own queue. The docs state this next to the partitioning feature, and configuration that asks for it fails at startup instead of silently losing order.
- **Scheduled delivery is capped by the 7-day visibility timeout.** Longer schedules stay in the Sinew store and are released later.
- **Scope growth.** It adds one transport and one test project. It did not replace another item; it was the smallest item in M4 and would have been cut first if M4 had slipped.

**Not claimed.** Throughput and cost figures for Storage Queues are not stated. Service Bus remains the recommended transport when topics, ordering or dead-lettering matter.

## What is built first, and why

This was the order for milestones M1 to M4. All of it is built.

Three work streams start immediately because they do not wait for each other.

**A. Dispatcher to outbox (roadmap 0.1). First, and on the critical path.**
Every later messaging item (consumer host, quarantine, scheduling, idempotency, batching, partitioning, encryption) needs events to flow from `PublishAsync` through the outbox to a consumer. Today they do not. It also decides the public shape of `[Message]`, `AddSinew()` and `UsePostgreSql()`, and public API mistakes are the only kind that cannot be fixed after 1.0. Starting here retires the largest design risk soonest.

**B. Independent core items, in parallel with A (roadmap 1.2, 1.4).**
Handler lifetimes and open-generic handlers touch the generator and the dispatcher, not messaging. They are cheap, they block migration claims, and they change the generated code that A will build on, so landing them early avoids rebasing the generator twice.

**C. Outbox ordering fix (roadmap 0.6).**
A known defect: two transactions staging one ordering key can invert. It is small, it sits in the store layer, and the partitioning guarantee in 2.2 is false without it. Doing it before more code depends on the current behaviour is cheaper than after.

The EF Core store is built right after A, because its design question (join the application's `DbContext` transaction, or own the connection) shapes the same public API as A. After A, B and C: consumer host (0.2), then error policies and quarantine (0.3), then scheduling and idempotency (0.4, 0.5), then observability (0.7). Then batching, partitioning, encryption in that order, as the roadmap explains. Azure Service Bus comes once the transport and store interfaces have survived the Tier 0 work, so the conformance kits are written against interfaces that have stopped moving.

## Milestones

Each milestone was planned to end in a tagged preview and a verification record in `stages.md`. No preview tag was made; the first tag is `v1.0.0-rc.1`.

| Milestone | Contents | Exit check | Status (2026-12-09) |
|---|---|---|---|
| M1 preview.1 | A, B, C | Sample publishes in a PostgreSQL transaction, relay sends, consumer handles; crash between commit and send loses nothing and duplicates nothing observable; ordering test passes | **Done** |
| M2 preview.2 | Consumer host, quarantine and replay, scheduling, idempotency, traces, health checks | Kill-and-restart test: a host dies mid-batch, another takes over, no message is lost; operator replays a quarantined message from the CLI | **Done.** Replay works through `QuarantineService`, and `sinew quarantine replay` calls the `MapSinewQuarantine` endpoints; the two halves are tested against each other in one process, not against a deployed service. Takeover is tested in memory, not with a real process kill ([stages](stages.md)) |
| M3 preview.3 | Batching, partitioning, encryption | Property tests for ordering per key and for batch atomicity; encryption tests for tamper, wrong key, rotation, nonce uniqueness | **Done.** The encryption design had no dedicated review; the outside security review of 2026-12-10 covered it and found F17 (fixed), and the owner accepted that review for gate 3 |
| M2 adds | EF Core store (SQL Server and PostgreSQL providers) | Passes the store conformance kit on both providers, joins the application's `DbContext` transaction, rolls back with it | **Done** ([ADR M4](../adr/M4-efcore-store.md)). SQL Server verified on LocalDB and on the SQL Server 2022 Linux container in CI; Azure SQL not verified |
| M4 rc.1 | Azure Service Bus transport, Azure Storage Queues transport, Key Vault provider ([ADR M9](../adr/M9-azure-key-vault-key-provider.md); no emulator exists, so the real service stays unverified) | Transports and key provider pass their kits (Storage Queues against Azurite in CI); soak run against the Service Bus emulator and, if the owner supplies a subscription, against the real service | **Released** as `1.0.0-rc.1` on 2026-12-09, and `1.0.0-rc.1.1` the same day. The kits pass: Service Bus against a fake client and the emulator, Storage Queues against Azurite, Key Vault against a fake. Not met: no soak run, and nothing ran against real Azure |
| M5 1.0 | Docs rewrite and cleanup (run once the feature set is stable, so they are not redone), migration guides, **Aspire e-commerce sample**, release gates below | Every gate below is recorded as passed | **Not done.** The docs rewrite and the Aspire sample are merged; the gates below say what is open |

## Release gates for 1.0

A 1.0 tag requires every line below. The Aspire sample is part of gate 8: it builds in CI, uses only released packages, and shows each 1.0 feature (outbox, consumer, quarantine and replay, scheduling, batching, partitioning, encryption, saga, traces in the Aspire dashboard). A line that cannot be verified here is reported as unverified, and the owner decides whether to ship.

1. **Public API frozen.** `PublicAPI.Unshipped.txt` moved to `Shipped` after review; package validation enabled against rc.1. Review looks for members that are more visible than intended. *Status (2026-12-09): done. The review is done ([findings F1 to F11](public-api-review.md); `PostgreSqlSchema.Quote`, finding F2, is internal). Every `Unshipped` file was moved to `Shipped` and `1.0.0-rc.1` was published, so the surface is frozen for the 1.0 line. `SinewApiBaselineVersion` in `build/Packaging.props` is `1.0.0-rc.1.3` (rc.1 until 2026-12-10), so a pack fails if it removes or changes an API that rc.1.3 shipped ([release mechanics](release-mechanics.md)).*
2. **Failure behaviour tested.** Crash, restart, duplicate delivery, lease loss, poison message, broker outage and store outage each have an automated test with a stated expected outcome. Where the guarantee is "at least once", the docs say so. *Status: the failure matrix and its tests exist ([failure behaviour](../guide/operations/failure-behaviour.md)). Broker outage is tested at the network level for Storage Queues (Azurite behind a connection-cutting proxy: send, receive) and against the fake namespace for Service Bus (send, receive, outage during handling). Open: no outage of a real Azure service, and a database outage is simulated by terminating one connection. Deferred until after 1.0 (owner decision, 2026-12-09): the real-Azure run is not a 1.0 gate, and the 1.0 notes say only the emulator, Azurite and fakes were used.*
3. **Security review.** Threat model for the envelope, contract allowlist, access guard, encryption and the CLI; findings fixed or recorded ([threat model](threat-model.md)), reviewed by someone outside the project. No secrets in logs, traces or quarantine listings (tested). Dependencies checked for licences (MIT, Apache-2.0, BSD, MPL-2.0 only) and known vulnerabilities. *Status: done (owner decision, 2026-12-10). The outside reviews of 2026-12-10 count as the independent review: a security review of the threat model and the code at `d70d947`, a docs review, and a review of the outbox store. Their findings are fixed or decided ([threat model](threat-model.md), [decisions](v1-decisions.md) item 12). The security review called itself a source review and said the plan still asked for a human sign-off; the owner accepts it in place of one. It was not a dedicated cryptography review. No-secrets tests exist (`NoSecretsInTelemetryTests`, `ConnectionStringSecretTests`, `PostgreSqlConnectionSecretTests`), and `LicenceTests` checks every dependency against `build/licence-allowlist.json`. The licence rule in `engineering-standards.md` now states the test-only Microsoft exception ([decisions](v1-decisions.md) item 7).*
4. **Performance recorded, at the end. Deferred until after 1.0 (owner decision, 2026-12-09): not a 1.0 gate. The docs make no performance claim until the numbers exist.** Benchmarks and the soak run once the feature set is frozen at rc.1, not before: numbers taken while the messaging code is still changing would be out of date at once, and a quiet pinned machine (self-hosted runner or fixed Azure VM) is needed for numbers we publish. Until then only the deterministic allocation gates run in CI. Nightly ratio checks against other libraries are optional. Benchmarks on a quiet machine against MediatR, Mediator and DispatchR, plus relay and consumer throughput and latency for PostgreSQL and Service Bus. The numbers and the machine go in the docs. No claim without a recorded number. *Status: not started. No pinned machine is registered and no benchmark workflow exists. CI runs the allocation gates and a `benchmarks-smoke` job that runs each case once with `--job dry`, which records no timings.*
5. **Native AOT and trimming.** AOT publish of each package in the verified set (Sinew, Sinew.Abstractions, Sinew.Messaging, the in-memory transport, the PostgreSQL store, the Storage Queues transport and Sinew.AspNetCore) with zero warnings or each warning documented; packages outside that set make no AOT claim. *Status: the seven packages above are verified on `net10.0` by `samples/MessagingAot` (messaging, in-memory, PostgreSQL, Storage Queues), `samples/ShopApi` (`Sinew.AspNetCore`) and the dispatch samples, with 0 warnings; `AotClaimTests` keeps the package claims to that set. The consumer host is covered too since 2026-12-09: `samples/ShopApi` calls `UseHost()` and `Subscribe(...)`, and its Native AOT run stages a message that the hosted relay delivers to an `IEventHandler` (in-memory store and transport). Since 2026-12-10 the host also runs under AOT with PostgreSQL and with Storage Queues (`samples/MessagingAot`, 7 checks), and `MessagingAot` and `ShopApi` publish and pass for `net10.0` (ILCompiler 10.0.16) and `net11.0` (ILCompiler 11.0.1) with no warnings, on Windows and in the Linux `native-aot` CI job for both frameworks (commit `cd99461`). Nothing is open for the verified set. See [stages](stages.md#production-hardening).*
6. **Soak and chaos. Deferred until after 1.0 (owner decision, 2026-12-09): not a 1.0 gate. The 1.0 notes say no soak run has been done.** At least a 24-hour run with injected faults; memory, handle and connection counts flat. *Status: not started. There is no soak workflow; `nightly.yml` builds and runs the normal test suite.*
7. **Compatibility.** net10.0 and net11.0 test matrix green; documented upgrade path for the envelope wire format (version 1 frozen, with a golden-file test). *Status: CI tests `net10.0` and `net11.0` on Linux and Windows. Envelope versions 1 and 2 (encrypted) have golden-file tests, and [SUPPORT.md](https://github.com/thomas-tran/sinew/blob/develop/SUPPORT.md) says every release reads the envelope versions of its own major and the previous one.*
8. **Docs.** Every page rewritten in plain language and checked by someone who has not read the design; every code sample compiled in CI; `stages.md`, README and guides match the code; no "planned" page is linked from a getting-started path. *Status: the rewrite is merged and `docs/scripts/check-samples.mjs` compiles the listed samples in CI. Open: the review by a reader who has not read the design; the migration guides for MassTransit and Mediator.Net exist but were not tried on a real solution or a recorded MassTransit message; the Aspire sample uses the released `1.0.0-rc.1.3` packages since 2026-12-10 (version in `Directory.Packages.props`, `SinewSampleVersion`; its quarantine endpoints are Sinew's own `MapSinewQuarantine`), does not show ordering per key by design (Storage Queues cannot order; see the sample's decision D3), and its dashboard traces page was checked by hand on 2026-12-10 (one order is one trace across the three services; the metrics and logs pages were not checked).*
9. **Supply chain.** Locked-mode restore, SBOM, build provenance attestation, reproducible build check, pinned action SHAs, `SECURITY.md` with a reporting channel. Decided 2026-12-07: packages are **not author-signed** (open-source project, no code-signing certificate for 1.0); nuget.org adds its repository signature on upload, and consumers verify provenance with `gh attestation verify`. Author certificate signing is an optional later step with no workflow code. *Status:* locked-mode restore, pinned action SHAs with least-privilege tokens and the reproducible-build check (two clean packs compared in CI) are in place. The release workflow writes an SPDX SBOM (Microsoft sbom-tool) and attests the packages and the SBOM keylessly (`actions/attest-build-provenance`). `1.0.0-rc.1` and `1.0.0-rc.1.3` were published with every package, on 2026-12-09 and 2026-12-10; the first release candidate to restore cleanly from nuget.org alone is `1.0.0-rc.1.3` (checked with a restore of all 17). `gh attestation verify` passes for all 35 attested files of `1.0.0-rc.1.3` on the GitHub release (2026-12-10, with the bundle from the public API, not signed in). It cannot pass for a package downloaded from nuget.org, whose repository signature changes the file, so the docs now point consumers at the release files. In `1.0.0-rc.1.3`, 16 of the 17 nuget.org packages come from the tag's first position (`237b444`) and match no attestation ([stages](stages.md#production-hardening)). Since 2026-12-10 the release workflow stops, before attesting and again before pushing, when nuget.org already has a version from another commit. SourceLink is off because the repository uses SHA-256 object IDs. A licence check of every dependency runs in `Sinew.Repository.Tests`. See [stages](stages.md#production-hardening) and the [threat model](threat-model.md).
10. **Support policy.** Semantic versioning, which versions get fixes, deprecation rules, and a changelog: [SUPPORT.md](https://github.com/thomas-tran/sinew/blob/develop/SUPPORT.md) and [CHANGELOG.md](https://github.com/thomas-tran/sinew/blob/develop/CHANGELOG.md) exist and are checked by `SupportPolicyTests`. *Status: done. The 12-month security window for a previous major is best effort, as decided on 2026-12-07 ([decisions](v1-decisions.md) item 8).*

## Risks

| Risk | Effect | Response |
|---|---|---|
| A public API shape is wrong | Breaking change after 1.0 | Ship three previews; sample and docs written against each before freeze |
| Service Bus behaviour differs from the emulator | A bug found only in production | Run the soak against the real service if a subscription is available; otherwise say in the 1.0 notes that only the emulator was used |
| Encryption design flaw | Data exposure | Use `AesGcm` from the platform, no custom primitives; independent review of the design before M3 closes |
| Storage Queues has fewer broker features than Service Bus | Users expect ordering or topics that it cannot give | The transport declares its capabilities; unsupported settings fail at startup; docs include a feature table |
| Scope growth | 1.0 never ships | Anything not in the table above waits for 1.x; items are added only by replacing another |
| Parallel work conflicts in the generator and the store interface | Rework | One writer per file set; merge before the next stream starts; interfaces frozen at the M2 exit |

## What I cannot verify here

The Aspire sample runs PostgreSQL and Azurite in containers, so its tests need Docker: CI runs them on Linux, and the Windows runners skip them. Three gates need what this environment does not have and are deferred past 1.0 by owner decision (2026-12-09): a run against real Azure Service Bus, Storage and Key Vault needs an Azure subscription (gate 2), a 24-hour soak needs a machine that stays on (gate 6), and benchmarks need a quiet pinned machine (gate 4). One open gate needs a person: a read of the docs by someone who has not seen the design, with a real try of the migration guides (gate 8). Gate 3's independent review is the outside reviews of 2026-12-10 (owner decision). The 1.0 notes report each of these as not done unless it has been done by the time of the tag.
