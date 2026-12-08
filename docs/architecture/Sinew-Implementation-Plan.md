# Sinew implementation plan: readiness, repository, packages and pipeline

> **Historical document.** Written during the design phase and not kept in step with the code. Interfaces, package names and numbers here are design targets; many are not built or differ (for example there is no `Sinew.AI`, Kafka, RabbitMQ or Aspire package). The code, the accepted ADRs and `docs/engineering/stages.md` are the source of truth. Do not copy a signature from this file.


| | |
|---|---|
| Status | Proposal for review |
| Date | 5 December 2026 |
| Inputs | [Architecture document](Sinew-Architecture.md) (content v0.3), [documentation site](docs/), [API sheet](docs/_authoring/API.md), [writer assumptions](docs/_authoring/ASSUMPTIONS.md) |
| Diagram | [08 Delivery pipeline](diagrams/08-delivery-pipeline.html) |

The library is named **Sinew** (formerly IntentDispatch), chosen on 5 December 2026 (section 2). The docs, API sheet, diagrams and package IDs already use it.

## 1. Are we ready to implement?

**Short answer: ready to start stage 1 (local core), not ready to commit to the whole programme.** The design is detailed enough to write code against: there is a canonical API sheet, 17 technical design pages with data structures, algorithms and DDL, and a test strategy with a conformance kit. Some decisions and evidence must still come first.

| Area | State | What is missing |
|---|---|---|
| Architecture and NFRs | Ready | Nothing for stage 1 |
| Public API (stage 1 surface) | Nearly ready | About 60 writer additions in `ASSUMPTIONS.md` need an accept or reject pass. Stage 1 needs only the Abstractions, `IDispatcher`, behaviors, hooks, validation and the test host |
| Technical design | Ready for stages 1 to 3 | Hyperscale pieces (CDC relay, cells) can wait for stage 5 |
| Test strategy | Ready | Pinned benchmark hardware and cloud test accounts are needed by stage 3 |
| Open decisions (architecture section 19) | 13 open | Three block stage 1: interceptors or static slots, validation engine on .NET 10, `SendAsync` throws plus `TrySendAsync`. Each needs a spike, not a meeting |
| Name, licence, visibility | Name chosen (Sinew); licence and visibility not decided | Trademark search and NuGet prefix reservation for `Sinew.`; licence and feed (section 1.1) |
| Team and ownership | Not decided | Stage 1 needs 2 to 3 engineers and a named platform owner; CODEOWNERS needs real teams |
| Unverified numbers | A few | Cosmos DB, DynamoDB, RabbitMQ and Pub/Sub size limits on the design pages were not in the fact-check pass |

### 1.1 Decisions only you can make (before the first commit)

1. **Name.** Decided: Sinew (section 2). Still needed: a trademark search, the GitHub organisation name and the NuGet prefix reservation.
2. **Visibility and licence.** Public open source on nuget.org, or internal on a private feed. This decides the feed, the publishing flow and the licence file.
   - Public: Apache-2.0 (explicit patent grant) or MIT (what Mediator and Wolverine use). Recommendation: Apache-2.0.
   - Internal: a private repository, a proprietary licence, and GitHub Packages or Azure Artifacts as the feed.
3. **GitHub location.** Organisation, repository name, and whether GitHub Enterprise features are available (artifact attestations on private repositories, required workflows, larger runners).
4. **Owners.** The platform team and the CODEOWNERS groups for core, messaging, transports, stores and docs.

### 1.2 Spikes in the first four weeks

Each spike produces a measured answer and an ADR, and its code stays in `spikes/` (deleted once the decision is recorded).

| Spike | Decides | Exit criterion |
|---|---|---|
| S1 Generic static slots vs interceptors | Open decision "Interceptors for call-site dispatch" | BenchmarkDotNet: `SendAsync` p50 and allocations against MediatR 12.5, Mediator and DispatchR; IDE responsiveness on a 500-handler solution |
| S2 Struct `Next` pipeline | Confirms the zero-allocation behavior chain | 0 B allocated per dispatch with three behaviors on .NET 10 and .NET 11 |
| S3 Validation on .NET 10 | Open decision "Validation engine on .NET 10" | Adapter over `Microsoft.Extensions.Validation` compiles on both targets with no ASP0029 leak into user code |
| S4 Generator on the .NET 10 SDK | The generator built against the .NET 10 Roslyn loads in the .NET 10 and .NET 11 SDKs and Visual Studio 2026 | A sample built with only the .NET 10 SDK installed |
| S5 Outbox on PostgreSQL (signal mode) | De-risks stage 3 early | Commit-to-send p99 under 50 ms at 1,000 msg/s on a laptop-class container |

## 2. Name

**Decision: Sinew.** The working name "IntentDispatch" was long (14 characters), and it described in-process dispatch, not the durable, governed, event-driven messaging that most of the design is about. The replacement had to be short, easy to say and spell, describes connecting services reliably, and is free as a NuGet ID prefix so it can be reserved.

Checked on 5 December 2026 against nuget.org (exact ID and prefix) and GitHub repository names:

| Candidate | Meaning | NuGet | GitHub | Fit |
|---|---|---|---|---|
| **Sinew** (chosen) | The tough, flexible tissue that connects muscle to bone: events as the connective tissue between services | No package and no `Sinew.` prefix in use | Small Ruby, R and Rust projects; no .NET | Robust and connecting; 5 letters; `dotnet sinew` reads well |
| Weir | A low dam that controls a river's flow | No `Weir.` prefix (one `FrigaT.Weir.*` family) | Search is swamped by "weird" | Fits flow control and back-pressure, less so events; often misspelt |
| Crier | A town crier announces news to everyone | Free (`TownCrier` exists) | Small projects | Fits publishing; says nothing about robustness |
| Tiding | "Tidings" are news | Free | Python projects | Event metaphor, but the singular reads oddly |
| Keel | The backbone that keeps a ship stable | Exact ID free, but `Keel.Infra.RabbitMQ` and others use the prefix | Many | Good metaphor; the prefix cannot be reserved |

Second round (same checks; the GitHub search hit its rate limit after Fidus):

| Candidate | Meaning | NuGet | GitHub | Fit |
|---|---|---|---|---|
| **Ordo** | Latin "order" | Free; no `Ordo.` packages | Ordo One's Swift benchmark tools; nothing notable in C# | Ordering and governance are core guarantees; 4 letters |
| **Certus** | Latin "sure, certain" | Free | Small unrelated projects | Certainty of delivery (effectively-once); 6 letters |
| Fidus | Latin "faithful, trustworthy" | Free | Fidus Writer (a JavaScript editor) | Faithful delivery; 5 letters |
| Firmus | Latin "strong, steadfast" | Free | Not checked | Robustness; says nothing about events |
| Rhizome | A root network that survives when parts are cut | Free | Rhizome's Conifer web archiver (Python) | Resilient distributed topology; harder to spell |
| Nuncio | An envoy or messenger | Free | Not checked | Messaging; carries a religious diplomatic meaning |
| Bollard | The post ships moor to; takes huge loads | Free | `bollard`, a popular Rust Docker client | Robust, but overlaps a known developer tool |
| Ballast | Weight that keeps a ship stable | Free | Not checked | Stability, but also means dead weight |

Taken or noisy in the second round: Mycelium (`Mycelium.Messages` exists), Aqueduct, Levee, Tessera, Reda (611 search hits).

Rejected because of strong existing owners in the same space: Axon (Axon Framework), Relay, Conduit, Herald, Courier, Envoy, Synapse, Cadence, Eventide, Corvus, Truss (`Truss.Messaging` exists).

With Sinew, the package family becomes `Sinew`, `Sinew.Abstractions`, `Sinew.Messaging`, `Sinew.Transport.Kafka`, `Sinew.Store.PostgreSql`, the CLI `dotnet sinew`, the configuration section `Sinew`, metrics `sinew.*` and the database schema `sinew`.

Before adopting any name: run a trademark search in your jurisdictions, check the domain and the GitHub organisation name, and reserve the NuGet prefix (section 4.6).

## 3. Repository layout

One repository holds every package, the docs and the samples. All packages are versioned together. Adapters depend on core internals and on the conformance kit, and a single version removes "which core works with which adapter" questions. Wolverine and MassTransit ship the same way.

```text
sinew/
├── .github/
│   ├── workflows/
│   │   ├── ci.yml                    # every pull request and push to main
│   │   ├── _build.yml                # reusable build, test and pack (workflow_call)
│   │   ├── conformance.yml           # reusable adapter conformance (workflow_call)
│   │   ├── nightly.yml               # full conformance, real clouds, deep suites, nightly packages
│   │   ├── weekly.yml                # scale suite and chaos (from stage 5)
│   │   ├── release.yml               # tag v*.*.* → pack, attest, approve, publish
│   │   ├── docs.yml                  # VitePress build on PR; deploy only when approved
│   │   └── codeql.yml
│   ├── actions/setup/action.yml      # composite: both .NET SDKs, NuGet cache, Node for docs
│   ├── CODEOWNERS
│   ├── dependabot.yml
│   ├── release.yml                   # release-note categories from PR labels
│   ├── ISSUE_TEMPLATE/
│   └── PULL_REQUEST_TEMPLATE.md
├── build/
│   ├── Packaging.props               # shared NuGet metadata, symbols, SourceLink, validation
│   ├── Analyzers.props               # analyzer severity, warnings as errors
│   ├── Generator.targets             # packs the generator into analyzers/dotnet/cs
│   ├── icon.png
│   └── public-api.md                 # how to update PublicAPI.*.txt
├── docs/                             # VitePress site (moved from this folder)
│   ├── architecture/                 # source architecture document and generator script
│   ├── adr/                          # ADR-001… extracted from the architecture document
│   └── ...
├── src/
│   ├── Sinew.Abstractions/          # net10.0;net11.0;netstandard2.0
│   ├── Sinew/                       # dispatcher, pipeline, admission
│   ├── Sinew.Generators/            # netstandard2.0, packed inside Sinew
│   ├── Sinew.Analyzers/             # netstandard2.0, analyzers and code fixes
│   ├── Sinew.Messaging/
│   ├── Sinew.AspNetCore/
│   ├── Transports/Sinew.Transport.{AzureServiceBus,EventHubs,RabbitMQ,Kafka,AmazonSqs,GooglePubSub,Dapr,PostgreSqlQueue,SqlServerQueue,InMemory}/
│   ├── Stores/Sinew.Store.{PostgreSql,SqlServer,EntityFrameworkCore,CosmosDb,DynamoDb}/
│   ├── Cloud/Sinew.Cloud.{Azure,Aws,GoogleCloud}/
│   ├── Codecs/Sinew.Codecs.{Protobuf,MessagePack,Avro}/
│   ├── Workflows/Sinew.Workflows.{DurableTask,Temporal,Dapr}/
│   ├── Interop/Sinew.Interop.{MassTransit,NServiceBus}/
│   ├── Sinew.AI/
│   ├── Sinew.Hosting.Serverless/
│   ├── Sinew.Aspire/
│   ├── Sinew.Testing/
│   ├── Sinew.Testing.Conformance/
│   ├── Sinew.Compat.MediatR/
│   └── Sinew.Tool/                  # dotnet tool: dotnet sinew
├── tests/
│   ├── Unit/<Package>.Tests/                 # one per src project
│   ├── Sinew.Generators.Tests/      # snapshot tests of generated code (Verify)
│   ├── Sinew.Analyzers.Tests/
│   ├── Conformance/Transport.<Name>.Tests/   # conformance kit run against containers or emulators
│   ├── Conformance/Store.<Name>.Tests/
│   ├── Sinew.Simulation.Tests/      # deterministic simulation of relay, consumer, saga, scheduler
│   ├── Sinew.Property.Tests/
│   ├── Sinew.Aot.Tests/             # publishes a sample with PublishAot and runs it
│   └── EndToEnd/Checkout.Tests/              # Aspire checkout slice
├── benchmarks/
│   ├── Sinew.Benchmarks/            # BenchmarkDotNet; baselines MediatR 12.5, Mediator, DispatchR
│   └── baselines/                            # committed results from pinned hardware
├── samples/
│   ├── GettingStarted/
│   ├── ECommerce/                            # AppHost, Storefront.Api, Orders, Inventory, Payments, Contracts
│   └── Migration.FromMediatR/
├── spikes/                                   # time-boxed, deleted after each ADR
├── Directory.Build.props
├── Directory.Build.targets
├── Directory.Packages.props                  # Central Package Management
├── global.json
├── nuget.config                              # package source mapping
├── Sinew.slnx
├── .editorconfig
├── LICENSE
├── README.md
├── CONTRIBUTING.md
├── SECURITY.md
└── CODE_OF_CONDUCT.md
```

Deferred packages (MQTT, MongoDB, SQLite) get no project until a team needs them, so nothing unfinished ships.

### 3.1 Build conventions

| Concern | Convention |
|---|---|
| SDK | `global.json` pins the .NET 11 SDK (`11.0.100`, `rollForward: latestFeature`), which builds both `net10.0` and `net11.0`. A separate CI job builds the samples with only the .NET 10 SDK, to prove the generator and analyzers load there |
| Target frameworks | `<TargetFrameworks>net10.0;net11.0</TargetFrameworks>` in `Directory.Build.props`; Abstractions adds `netstandard2.0`; generator and analyzers are `netstandard2.0` |
| Generator Roslyn version | `Microsoft.CodeAnalysis.CSharp` pinned to the version in the .NET 10.0.1xx SDK, so it loads in both SDKs (architecture section 14.1) |
| Packages | Central Package Management in `Directory.Packages.props`. `Microsoft.Extensions.*` versions are conditioned per target (10.x for `net10.0`, 11.x for `net11.0`). Lock files (`packages.lock.json`) with `--locked-mode` in CI |
| Package sources | `nuget.config` with package source mapping: everything from nuget.org, `Sinew.*` nightly builds from the GitHub Packages feed only |
| Quality | `TreatWarningsAsErrors`, nullable enabled, `AnalysisLevel=latest-recommended`, `IsAotCompatible=true` and `IsTrimmable=true` on runtime packages so trim and AOT warnings fail the build |
| Public API | `Microsoft.CodeAnalysis.PublicApiAnalyzers` with `PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt` per project and target; CODEOWNERS on these files |
| Solution | `Sinew.slnx` (the XML solution format, default in the .NET 10 SDK) |
| Tests | xUnit v3 on Microsoft.Testing.Platform, Verify for generator snapshots, Testcontainers for .NET, CsCheck or FsCheck for property tests, BenchmarkDotNet. No FluentAssertions 8 or later (commercial licence) |

## 4. NuGet packages

### 4.1 Package set

The package list is in [reference/packages](docs/reference/packages.md): 10 transports, 5 stores, 3 cloud, 3 codecs, 3 workflow, 2 interop, plus core, messaging, ASP.NET Core, AI, serverless, Aspire, testing, conformance, MediatR compatibility and the CLI tool. About 37 packages at general availability. Packages ship by stage: stage 1 publishes only Abstractions, Sinew, AspNetCore, Testing, Compat.MediatR and Tool as previews.

### 4.2 Versioning

| Rule | Choice |
|---|---|
| Scheme | Semantic Versioning 2.0, all packages in lockstep |
| Source of the version | Git tags through MinVer (`v1.2.0` → `1.2.0`). No version numbers in project files |
| Pre-releases | `1.0.0-preview.N` from `main` until general availability; `-rc.N` before each major |
| CI builds | `1.1.0-ci.<run>` to the GitHub Packages feed only, never to nuget.org |
| Nightly | `1.1.0-nightly.<yyyymmdd>` to GitHub Packages |
| Servicing | `release/1.x` branches for patches after `main` moves to the next major |
| Wire and store versions | Versioned separately from packages (architecture section 18.3), so a package patch never changes the envelope or schema |

### 4.3 Package contents and metadata

Shared in `build/Packaging.props`, so a package project contains only its description, tags and README:

```xml
<Project>
  <PropertyGroup>
    <Authors>Sinew contributors</Authors>
    <PackageLicenseExpression>Apache-2.0</PackageLicenseExpression>  <!-- decision 1.1.2 -->
    <PackageProjectUrl>https://github.com/ORG/sinew</PackageProjectUrl>
    <PackageIcon>icon.png</PackageIcon>
    <PackageReadmeFile>README.md</PackageReadmeFile>              <!-- per package -->
    <PublishRepositoryUrl>true</PublishRepositoryUrl>             <!-- SourceLink is built into the SDK -->
    <EmbedUntrackedSources>true</EmbedUntrackedSources>
    <IncludeSymbols>true</IncludeSymbols>
    <SymbolPackageFormat>snupkg</SymbolPackageFormat>
    <ContinuousIntegrationBuild Condition="'$(CI)' == 'true'">true</ContinuousIntegrationBuild>
    <Deterministic>true</Deterministic>
    <EnablePackageValidation>true</EnablePackageValidation>
    <!-- After 1.0: <PackageValidationBaselineVersion>1.0.0</PackageValidationBaselineVersion> -->
    <GenerateDocumentationFile>true</GenerateDocumentationFile>
  </PropertyGroup>
</Project>
```

- **Package validation** checks that every target exposes the same API and, once a baseline is set, that no release breaks the previous one. Together with the public-API analyzer, it enforces the "one public API on both targets" rule.
- **Generator and analyzers ship inside `Sinew`** under `analyzers/dotnet/cs`, not as separate packages, so a single reference brings the matching generator. `buildTransitive/Sinew.props` sets `InterceptorsNamespaces` and the `CompilerVisibleProperty` items.
- **The CLI** is a .NET tool package (`PackAsTool`, `ToolCommandName=dotnet-sinew`), so it runs as `dotnet sinew`.
- **A build check fails** if a packable project has no description, no README or no `PublicAPI` files.
- **Templates** (`dotnet new sinew-service`) are a later package, after the API settles.

### 4.4 Dependencies

- Lowest supported versions of third-party SDKs (Azure, AWS, Google, Confluent, RabbitMQ, Npgsql) are declared and tested in the nightly run; Dependabot raises the tested upper version.
- `NuGetAudit` is on, and high or critical advisories fail CI.
- No package references another vendor's SDK unless it is that vendor's adapter. Core and Messaging depend only on `Microsoft.Extensions.*`.

### 4.5 Feeds and publishing

| Build | Feed | Credential |
|---|---|---|
| Pull request | None (artifacts on the workflow run) | None |
| Push to `main`, nightly | GitHub Packages (`https://nuget.pkg.github.com/ORG/index.json`) | `GITHUB_TOKEN` with `packages: write` |
| Release tag | nuget.org (public) or the private feed (internal) | nuget.org **Trusted Publishing**: the workflow exchanges a GitHub OIDC token for a short-lived API key through `NuGet/login`. No long-lived API key is stored anywhere |

Trusted Publishing needs a policy on nuget.org bound to the repository and the `release.yml` workflow, and `permissions: id-token: write` on the publish job. Releases also run in a GitHub environment (`nuget-production`) that requires approval from a platform owner.

### 4.6 Identity, signing and provenance

- **Prefix reservation.** Apply to nuget.org to reserve the `Sinew.` prefix. Reserved packages show a verified mark, and nobody else can publish under the prefix.
- **Signing.** nuget.org repository-signs every package. An author signature needs a code-signing certificate; it is optional, and worth adding only if consumers require it.
- **Provenance.** `actions/attest-build-provenance` attests each `.nupkg` (SLSA build provenance), and `gh attestation verify` checks it. On private repositories this needs GitHub Enterprise Cloud.
- **SBOM.** An SPDX SBOM is generated per release and attached to the GitHub release.

## 5. Pipeline

The [delivery pipeline diagram](diagrams/08-delivery-pipeline.html) shows the flow: every pull request builds, tests and runs gates; the merge queue merges green changes; nightly runs the deep suites; a release tag packs, attests, waits for approval and publishes.

### 5.1 Workflows

| Workflow | Trigger | Jobs | Required to merge |
|---|---|---|---|
| `ci.yml` | Pull request, merge queue, push to `main` | `changes` (which projects changed), `build-test` (Linux and Windows, `net10.0` and `net11.0`), `generator-snapshots`, `aot`, `sdk10-compat`, `conformance` (changed adapters only), `pack` (package validation, public API), `benchmarks-smoke` (report only), `docs` | All except `benchmarks-smoke` |
| `codeql.yml` | Pull request, weekly | CodeQL for C# and JavaScript (docs) | Yes |
| Dependency review | Pull request | `actions/dependency-review-action` fails on new vulnerable or disallowed-licence packages | Yes |
| `nightly.yml` | Schedule (02:00 UTC), manual | Conformance for every adapter, including real Azure, AWS and Google services through OIDC; simulation with 1,000,000 seeds; long property tests; Aspire end-to-end checkout; full benchmarks on a pinned self-hosted runner; nightly packages to GitHub Packages | No (opens an issue on failure) |
| `weekly.yml` | Schedule, from stage 5 | Scale suite (tier throughput, overload, hot keys, failover) and chaos on the staging environment | No |
| `release.yml` | Tag `v*.*.*` | Reuses `_build.yml`, packs with the tag version, SBOM, provenance, GitHub release draft, then `publish` in the `nuget-production` environment | Not applicable |
| `docs.yml` | Pull request (build), release (deploy) | VitePress build with dead-link checking; deploy to GitHub Pages only once publishing is approved | Build only |

### 5.2 Pull request workflow (sketch)

```yaml
name: ci
on:
  pull_request:
  merge_group:
  push:
    branches: [main]
permissions:
  contents: read
concurrency:
  group: ci-${{ github.ref }}
  cancel-in-progress: true

jobs:
  changes:
    runs-on: ubuntu-latest
    outputs:
      adapters: ${{ steps.filter.outputs.adapters }}
    steps:
      - uses: actions/checkout@<sha>
      - id: filter
        run: ./build/changed-adapters.sh "${{ github.event.pull_request.base.sha || github.event.before }}"   # prints a JSON array

  build-test:
    strategy:
      fail-fast: false
      matrix:
        os: [ubuntu-latest, windows-latest]
        tfm: [net10.0, net11.0]
    runs-on: ${{ matrix.os }}
    steps:
      - uses: actions/checkout@<sha>
        with: { fetch-depth: 0 }                 # MinVer needs tags
      - uses: ./.github/actions/setup              # .NET 10 and 11, NuGet cache keyed on lock files
      - run: dotnet restore --locked-mode
      - run: dotnet build -c Release --no-restore
      - run: dotnet test -c Release --no-build -f ${{ matrix.tfm }} --filter "Category!=Conformance"
        env: { SIM_SEEDS: "1000" }

  aot:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@<sha>
      - uses: ./.github/actions/setup
      - run: dotnet publish tests/Sinew.Aot.Tests -c Release -r linux-x64 -p:PublishAot=true -warnaserror
      - run: ./tests/Sinew.Aot.Tests/bin/Release/net10.0/linux-x64/publish/Sinew.Aot.Tests

  conformance:
    needs: changes
    if: needs.changes.outputs.adapters != '[]'
    uses: ./.github/workflows/conformance.yml   # containers and emulators; no cloud credentials on PRs
    with:
      adapters: ${{ needs.changes.outputs.adapters }}

  pack:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@<sha>
        with: { fetch-depth: 0 }
      - uses: ./.github/actions/setup
      - run: dotnet pack -c Release -o artifacts   # package validation and public API run here
      - uses: actions/upload-artifact@<sha>
        with: { name: packages, path: artifacts/*.*nupkg }
```

### 5.3 Release workflow (sketch)

```yaml
name: release
on:
  push:
    tags: ['v*.*.*']
permissions:
  contents: read

jobs:
  build:
    uses: ./.github/workflows/_build.yml        # same build, tests and pack as CI
    with: { configuration: Release }

  attest:
    needs: build
    runs-on: ubuntu-latest
    permissions: { id-token: write, attestations: write, contents: write }
    steps:
      - uses: actions/download-artifact@<sha>
        with: { name: packages, path: artifacts }
      - uses: actions/attest-build-provenance@<sha>
        with: { subject-path: 'artifacts/*.nupkg' }
      - run: gh release create "$GITHUB_REF_NAME" artifacts/* --draft --generate-notes
        env: { GH_TOKEN: ${{ github.token }} }

  publish:
    needs: attest
    runs-on: ubuntu-latest
    environment: nuget-production                # required reviewers: platform owners
    permissions: { id-token: write }
    steps:
      - uses: actions/download-artifact@<sha>
        with: { name: packages, path: artifacts }
      - uses: NuGet/login@<sha>                   # Trusted Publishing: OIDC → short-lived key
        id: login
        with: { user: ${{ vars.NUGET_USER }} }
      - run: dotnet nuget push "artifacts/*.nupkg" --api-key "${{ steps.login.outputs.NUGET_API_KEY }}" --source https://api.nuget.org/v3/index.json --skip-duplicate
```

`.snupkg` symbol packages are pushed alongside the `.nupkg` files automatically. Pin every action to a full commit SHA; the tags in comments are for reading only. Check the current `NuGet/login` inputs and outputs against its README when wiring it up.

### 5.4 Conformance environments on pull requests

| Adapter | Pull request (container or emulator) | Nightly (real service) |
|---|---|---|
| PostgreSQL, SQL Server | Official images | Azure Database, Amazon RDS or Aurora, Cloud SQL |
| RabbitMQ | `rabbitmq:4` | Amazon MQ |
| Kafka | `apache/kafka` (KRaft) | Confluent Cloud or Event Hubs Kafka; MSK |
| Azure Service Bus, Event Hubs | Microsoft emulators | Real namespaces |
| Amazon SQS, SNS, DynamoDB | LocalStack (check its current licence terms for CI use) or ElasticMQ and DynamoDB Local | Real account |
| Google Pub/Sub | Pub/Sub emulator | Real project |
| Cosmos DB | Linux emulator | Real account |

Nightly cloud runs authenticate through OIDC federation (Azure workload identity federation, AWS IAM role trust, Google Workload Identity Federation), create resources with a run tag, and delete them at the end. No cloud secrets are stored in the repository.

### 5.5 Branches, reviews and repository settings

- **Trunk-based.** Short-lived branches into `main`; `release/N.x` for servicing.
- **Rulesets on `main`.** Pull request required, 1 approval (2 for `src/**/PublicAPI.*.txt`, `Sinew.Abstractions` and `build/`), CODEOWNERS review, required checks, linear history, merge queue so the long conformance jobs run once per merge group.
- **Security settings.** Secret scanning with push protection, Dependabot alerts and updates (NuGet grouped by family, GitHub Actions, npm for docs), private vulnerability reporting through `SECURITY.md`.
- **Workflow hardening.** `permissions: contents: read` by default; `pull_request`, never `pull_request_target`, for forks; cloud credentials only in `nightly.yml` and `release.yml` on `main`; environments protect release secrets.
- **Labels drive release notes.** `.github/release.yml` groups merged PRs into Breaking, Features, Fixes, Docs and Dependencies.

### 5.6 Runners and cost

- Pull requests run only the conformance jobs for adapters a change touches; a core change runs all of them, through the merge queue.
- Benchmarks that gate anything run on one pinned self-hosted runner, never on shared runners, where noise makes the numbers meaningless. Shared-runner benchmark smoke tests only comment on the PR.
- The nightly cloud bill is bounded by tearing down per-run resources and by using the smallest SKUs that support each feature (for example Service Bus Premium only for the partitioned-namespace test).

## 6. Stage 1 backlog (first quarter)

| Epic | Contents | Done when |
|---|---|---|
| Repository and pipeline | Layout in section 3, `ci.yml`, `codeql.yml`, `release.yml` publishing previews to GitHub Packages | A tagged preview publishes end to end |
| Spikes S1 to S4 | Section 1.2 | ADRs recorded; spike code deleted |
| Abstractions | Message, handler, behavior and hook interfaces; attributes | `PublicAPI.Shipped.txt` reviewed by the platform owner |
| Generator | Handler discovery, generic static slots, DI registration, pipeline emission | Snapshot tests; no reflection in the dispatch path |
| Dispatcher | `SendAsync`, `TrySendAsync`, `PublishAsync` (local), `StreamAsync`, behaviors, hooks, validation adapter | Benchmarks meet the NFR targets against MediatR 12.5, Mediator and DispatchR |
| Analyzers | SNW0001, SNW0002, SNW0101, SNW0102, SNW0201 with code fixes | Analyzer tests |
| Testing | `TestHost`, `FakeDispatcher` | Used by the samples' tests |
| MediatR compatibility | `IRequest<T>`, `ISender`, `IPipelineBehavior<,>` shims | A MediatR sample migrates by changing package references |
| AOT and SDK compatibility | AOT sample; build with the .NET 10 SDK only | Both CI jobs green |
| Docs | Getting started and handlers pages tested against real code | Every code sample on those pages compiles in CI |

Stages 2 to 5 follow architecture section 18.2.

## 7. Risks

| Risk | Mitigation |
|---|---|
| The docs describe more than will exist for several quarters | Mark pages "planned" until the feature ships; `ASSUMPTIONS.md` items stay proposals until accepted |
| Public API churn after preview users adopt it | Public-API analyzer and package validation; previews say so in the version |
| The generator breaks in a future SDK or IDE | S4 spike and the `sdk10-compat` job; generator snapshot tests in both SDKs |
| Conformance against emulators passes but real services differ | Nightly real-service runs are authoritative (design/testing-strategy) |
| CI cost and duration grow with 10 transports | Changed-adapter matrix on PRs, merge queue, nightly for the rest |
| Trademark conflict with "Sinew" found late | Trademark search and prefix reservation before the first public package |
