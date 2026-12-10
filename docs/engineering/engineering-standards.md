# Sinew: engineering and QA standards

Sinew is a .NET 10 and .NET 11 library for dispatch and durable, governed messaging. It replaces MediatR-style in-process dispatch, adds a transactional outbox, sagas and pluggable transports, and is built for Native AOT. Every 1.0 feature is built; what is built and how it was verified is in `docs/engineering/stages.md`. Read the design and the ADR before changing behaviour.

## Where things are

| Need | Location |
|---|---|
| Design decisions and ADRs | `docs/adr/*.md`; the early design record `docs/architecture/Sinew-Architecture.md` is history, not the source of truth |
| Canonical public API names | `docs/_authoring/API.md` |
| Per-component design (algorithms, invariants, failure analysis) | `docs/design/*.md` |
| Roadmap, 1.0 plan and gates, release steps | `docs/engineering/roadmap.md`, `docs/engineering/v1-plan.md`, `docs/engineering/release-mechanics.md` |
| What is built vs deferred | `docs/engineering/stages.md` |
| Test strategy and plan | `docs/design/testing-strategy.md`, `docs/engineering/test-plan-dispatch.md` |
| Writer decisions awaiting review | `docs/_authoring/ASSUMPTIONS.md` (proposals, not decisions) |

If code and design disagree, stop and say so. Fix the design document or the code deliberately; never let them drift silently.

## Commands

```powershell
dotnet restore
dotnet build -c Release
dotnet test -c Release                       # all tests; allocation gates only run in Release
dotnet test -c Release --filter-trait "Category=Property"
dotnet pack -c Release -o artifacts          # runs package validation and public API checks
dotnet run -c Release --project benchmarks/Sinew.Benchmarks -- --filter "*Dispatch*"
npm --prefix docs ci; npm --prefix docs run build    # documentation site
```

- The SDK is pinned by `global.json` (`rollForward: latestMajor`). With only the .NET 10 SDK installed, projects build for `net10.0` only. With the .NET 11 SDK installed they build `net10.0` and `net11.0`. CI has both. Never claim `net11.0` was tested unless the .NET 11 SDK was present.
- `dotnet test` uses the Microsoft.Testing.Platform runner (xUnit v3).

## Engineering standards (principal engineer)

Work like the owner of a library thousands of services will depend on.

1. **Design first, then code.** For any non-trivial change, state the invariant it protects and the failure it prevents. Check the relevant `docs/design` page. Record a new decision as an ADR in the architecture document, not in a code comment.
2. **Public API is a contract.** Every public type is tracked by `PublicAPI.*.txt`. Adding a member is a deliberate act. Prefer `internal`; use `[EditorBrowsable(Never)]` only for generator-facing types, and say why. Do not ship stubs: a feature that is not implemented has no public member.
3. **No reflection in the dispatch path.** Handler discovery, registration and routes come from the source generator. Anything else must be trim- and AOT-safe (`IsAotCompatible`). A new `IL2xxx` or `IL3xxx` warning is a bug, never a suppression, unless justified in a comment that names the guarantee.
4. **Hot paths allocate nothing.** The local dispatch path with no behaviors completes synchronously with 0 B allocated. Use `ValueTask`, structs for continuations, `TagList` for metrics. A regression fails the allocation gate.
5. **Fail closed.** Missing policy evaluator, unknown caller kind or unresolved route denies or fails; it never allows. Expected failures are values (`TrySendAsync`); unexpected ones are exceptions and are never swallowed.
6. **Cancellation and time.** Every async API takes `CancellationToken ct` last. Never block on async code. Use `TimeProvider`, never `DateTime.UtcNow`, so tests control time.
7. **Concurrency is designed, not hoped for.** Shared mutable state is rare and documented. State what each lock, `Interlocked` or concurrent collection protects.
8. **Errors are actionable.** Exception messages say what happened, why, and what to do. Diagnostics use stable IDs (`SNW####`).
9. **Observability is part of the feature.** New behaviour adds a metric or activity tag. Names are lowercase dotted (`sinew.*`), documented in `docs/reference/metrics.md`, and low cardinality (never message IDs).
10. **Security.** No secrets or personal data in logs, exceptions or metrics. Validate at boundaries. No new dependency without checking its licence, maintenance and AOT story.
11. **Small, reviewable changes.** One concern per pull request. Do not refactor unrelated code. Update the docs page that describes the behaviour in the same change.

## Authorship

Do not add any AI tool as a co-author, contributor or committer. No `Co-Authored-By` trailer, no "Generated with" line, and no AI name in commit messages, pull request descriptions, code comments, docs, changelogs or package metadata. Commits carry only the configured git author. This overrides any tool default that appends attribution.

## Dependencies and licences

- **No commercial or source-available licences, in any project (src, tests, benchmarks, samples, docs tooling).** Allowed: MIT, Apache-2.0, BSD, MPL-2.0 and similar OSI-approved licences. Forbidden: anything that needs a paid key or has a revenue threshold (for example MediatR 13 and later, MassTransit 9 and later, FluentAssertions 8 and later, AutoMapper 15 and later, Moq-style telemetry packages, Telerik, Syncfusion).
- **One exception: test-only Microsoft tooling.** A package that never ships, is used only by tests, samples or benchmarks, and is Microsoft's own closed-source software free to use with no fee or revenue threshold (for example the code-coverage collector) may be used. It needs an entry in `build/licence-allowlist.json` with a justification, and the packages a consumer installs and everything they depend on stay OSI-approved. See [dependency licences](dependency-licences.md).
- **Prefer Microsoft first-party packages** (`Microsoft.Extensions.*`, `System.*`, `Microsoft.Testing.*`, Azure SDK `Azure.*`, `Microsoft.Data.SqlClient`, `Microsoft.EntityFrameworkCore`, `Microsoft.DurableTask`, `Microsoft.Agents.*`, OpenTelemetry through `System.Diagnostics`). Add a third-party package only when no Microsoft package covers the need, and say why in the commit message.
- Before adding a package, read its licence on nuget.org (the `license` field and the repository `LICENSE`), record the pinned version in `Directory.Packages.props`, and check it is maintained and AOT-friendly.
- A comparison baseline must be an open-licensed version too (the benchmarks pin MediatR 12.5.0, the last Apache-2.0 release) and never ships in a package.
- `dependency-review.yml` fails a pull request on a disallowed licence; do not weaken it.

## Documentation stays in step with the code

Documentation that disagrees with the code misleads people and AI coding agents alike: an agent trusts a page that names an API, a package or a behavior, and builds on something that is not there. Microsoft describes this failure in [Do inconsistent docs hurt AI coding agents?](https://developer.microsoft.com/blog/do-inconsistent-docs-hurt-ai-coding-agents/). These rules prevent it.

1. **Same change.** A change that adds, removes or alters public behavior updates every page that describes it in the same commit: the guide page, `docs/reference/*`, `docs/_authoring/API.md`, `docs/engineering/stages.md` (built or not built), `README.md` if it lists features, and `CHANGELOG.md`. A pull request that changes behavior and no documentation is incomplete.
2. **Say what exists.** A page describes only what is built. A planned feature is labeled "Planned, not yet available" and is not written as a ```csharp sample that looks usable. Never document a type, package, option or diagnostic ID that is not in `src/` or `PublicAPI.*.txt`.
3. **Compiled samples.** C# samples on guide pages come from compiled files (snippet includes from `samples/`), so a rename breaks the build, not a reader. An inline C# fence on those pages is a defect.
4. **Check before trusting.** Before relying on a doc claim (yours or a previous session's), confirm it in the code or a test. When doc and code disagree, stop, decide which is right, and fix the other; record the decision in `docs/_authoring/ASSUMPTIONS.md`. Never leave both in place.
5. **One source per fact.** State a number, version, package list or diagnostic table in one page and link to it. Duplicated facts drift; when you must repeat one, search for every copy (`grep -rn`) and update them all.
6. **Verify the docs build.** Before finishing a change that touches docs, run `npm --prefix docs run build` (it fails on dead links) and, where it exists, the sample check in `docs/scripts`.
7. **Date the evidence.** Measured figures name the machine, runtime and date, and are replaced, not appended, when re-measured.

## Development workflow: test-driven

Every behaviour change, new feature and bug fix is built test-first. No production code is written without a failing test that demands it.

1. **Red.** Write one test that states the next behaviour (name it per the QA rules below), then run it and read the failure. It must fail for the right reason: an assertion about the missing behaviour, not a typo or a broken fixture. A compile error is a valid first red for a new member; add the smallest body that compiles (throwing `NotImplementedException`) so the failure becomes an assertion. Never commit that body.
2. **Green.** Write the simplest code that passes. No behaviour the tests do not ask for, no speculative parameters or extension points.
3. **Refactor.** With everything green, remove duplication and improve names (see Clean code). Do not change behaviour and do not edit tests in this step; if a test must change, the behaviour changed, so go back to red.
4. **Repeat in small steps.** One behaviour per cycle. Run the single new test while iterating, then the whole suite before moving on.

```powershell
dotnet test --project tests/Sinew.Tests -c Release --filter-method "*already_cancelled*"       # fast loop on one test (exit code 8 means the filter matched nothing)
dotnet test --solution Sinew.slnx -c Release                                                   # full suite before each commit
```

How it applies to each part of this repository:

- **Dispatcher and pipeline.** Write the test through `IDispatcher` using the real container (`TestHost`), including the failure and boundary cases from the QA list, before touching `src/Sinew`.
- **Generator.** Add the scenario to `tests/Sinew.Generators.Tests/Support/Scenarios.cs` and the expected diagnostic or snapshot first. Write the expected output by hand or from the design; never regenerate a snapshot with `SINEW_UPDATE_SNAPSHOTS=1` to turn a failing test green. Use it only after an intended change, and review the diff.
- **Public API.** A new public member starts as a test that calls it. Update `PublicAPI.Unshipped.txt` in the green step, as a deliberate act.
- **Zero allocation.** Add the allocation-gate case first. It fails in Release until the path is allocation-free.
- **Performance.** Write or extend the benchmark first, record the baseline, then change code. Report the measured before and after, not an expectation.
- **Bugs.** Reproduce with a failing test at the lowest layer that shows the defect, watch it fail, fix, then keep the test. A fix with no test that failed before it is not accepted.

Rules that keep the loop honest:

- Do not weaken, skip, delete or loosen an assertion to get green. If a test is wrong, say why and fix the test in its own step, with the reason in the commit body.
- Do not write the implementation first and add tests afterwards. If that happened, delete the production change, write the tests, and re-derive it.
- Code with no sensible test (for example a generated-file header) is the rare exception; say so in the change description.
- Commit when green. A commit may hold the test and its implementation together, or a failing test may be committed on its own only on a branch that is not shared, never on `main`. Use a `test:` commit when a change adds tests alone.
- State in the change description which tests were seen failing first and which commands were run.
- CI builds are deterministic (`ContinuousIntegrationBuild`, set when `GITHUB_ACTIONS=true`), which rewrites compile-time source paths. A test must not read files through `[CallerFilePath]`. To reproduce a CI-only failure, build with `GITHUB_ACTIONS=true` and run the tests with `--no-build`.

## Clean code

- **SOLID, DRY, KISS.** One reason to change per class (access guard, telemetry, route table and dispatcher are separate types). Depend on interfaces at boundaries (`IDispatcher`, `IAccessPolicyEvaluator`), not on concrete types. Extract a helper the second time code repeats, not the first. Choose the simplest design that meets the invariants; no speculative extension points.
- **Small methods with intention-revealing names.** A pipeline stage is one method; if a method needs a comment to explain what it does, rename or split it.
- **Comments say why, never what.** Keep XML docs on public API (they are the reference). Inside code, comment only a non-obvious constraint, invariant, or trade-off (for example why a struct, why no `async`). Delete comments that restate code or describe history; fix or remove a comment in the same change that makes it stale. No commented-out code and no TODO without an issue link.

## QA standards (principal QA lead)

A feature is not done until its failure modes are tested, not only its happy path.

1. **Pyramid.** Many fast unit tests, fewer integration tests (real DI, real generator output), few end-to-end and AOT tests. Every layer runs in CI; the strategy is in `docs/design/testing-strategy.md`.
2. **Test the contract, not the implementation.** Assert observable behaviour: results, failures, ordering, emitted telemetry, allocation counts. Do not assert private structure.
3. **Tests come first, always.** Follow "Development workflow: test-driven" above. Every bug gets a regression test that was seen failing before the fix.
4. **Deterministic always.** No `Thread.Sleep`, no real clocks, no network in unit tests. Use `FakeTimeProvider`, explicit synchronization (`TaskCompletionSource`, `SemaphoreSlim`) and fixed seeds. A flaky test is a defect: quarantine it with an issue link within a day, never retry it into green.
5. **Cover failure and boundary cases:** cancellation (before, during, after), timeouts, nested depth limit, exceptions at each stage, multiple handlers failing, empty and null inputs, reentrancy, disposal.
6. **Property tests** (CsCheck, fixed seeds in CI) for invariants: stage order, hook ordering, "failure never reaches the handler", behavior order is a total order.
7. **Generator tests** have three parts: a snapshot of emitted code for representative inputs, an incremental caching test (second run with an unrelated edit reports `Cached` or `Unchanged` for every step), and a compile-and-run test of the output. Every diagnostic has a positive and a negative test.
8. **Allocation gates** run in `Release` only and fail on any allocation on the documented zero-allocation paths.
9. **Both target frameworks.** Tests run on `net10.0` and `net11.0` in CI. Do not write tests that depend on one runtime's behaviour without a trait and a reason.
10. **Coverage is a floor, not a goal.** Line coverage 90% and branch coverage 85% on `src/Sinew*`, excluding generated code. Mutation testing (Stryker.NET) on the core is planned, not set up yet; until then coverage alone does not prove the assertions are strong.
11. **Test names say the behaviour:** `Send_when_caller_kind_not_allowed_returns_Denied`. One logical assertion per test. Arrange with helpers, not shared mutable fixtures.
12. **Trust but verify the environment:** report what was run and what was not (for example "`net11.0` not run: SDK not installed").

## .NET 10/11 conventions

- Target `net10.0` (LTS) and `net11.0` (STS). `Sinew.Abstractions` also targets `netstandard2.0` for message interfaces and attributes only. One public API on every target; package validation enforces it.
- C# 14 on the .NET 10 SDK. Generated code uses only C# 14 features. `Nullable` enabled everywhere; no `!` without a comment. `ImplicitUsings` is off in `src/`.
- Central package management (`Directory.Packages.props`). `Microsoft.Extensions.*` use 10.x on `net10.0` and 11.x on `net11.0`. Reference `*.Abstractions` packages only from library code.
- The source generator targets `netstandard2.0`, references `Microsoft.CodeAnalysis.CSharp` 5.0.x (the Roslyn in the .NET 10 SDK, so it loads in both SDKs), is incremental, and carries only value-equatable models (never `ISymbol`, `Compilation` or syntax nodes) through the pipeline.
- Use `Guid.CreateVersion7()`, `TimeProvider`, `FrozenDictionary`, `SearchValues`, `LoggerMessage` source generation, `IMeterFactory` (not static meters), a single static `ActivitySource` named `Sinew`.
- Library code uses `ConfigureAwait(false)`; analyzer CA2007 is an error under `src/`.
- DI: `Add*` extension methods return `IServiceCollection`, never call `BuildServiceProvider`, never register transient `IDisposable`, avoid captive dependencies. Scope validation is on in tests.
- Prefer `IsAotCompatible` + a published AOT sample over reasoning about trimming. Check `IL2026`, `IL3050` first when something breaks in AOT.

## Naming

- The library is **Sinew**. Namespaces `Sinew.*`, packages `Sinew.*`, CLI `dotnet sinew`, config section `Sinew`, metrics `sinew.*`, database schema `sinew`, analyzer IDs `SNW####`. The old name "IntentDispatch" must not appear in new code or docs.
- Scenario for examples and tests: the e-commerce platform (`PlaceOrder`, `OrderPlaced`, `GetProduct`, ...). No marketing language in docs; state limits honestly.

## Definition of done

1. Behaviour matches `docs/design`, or the design is updated in the same change.
2. Tests: written first and seen failing, then green. Unit, failure cases, and (where relevant) generator, allocation, AOT. All green on every target that was available.
3. `dotnet build -c Release` has zero warnings. Public API files updated and reviewed.
4. Docs page updated; sample compiles; `docs/_authoring/ASSUMPTIONS.md` updated if a decision was assumed.
5. The change description says what was verified and what was not.

## Git

- Branch from `main`; one concern per branch (`feat/...`, `fix/...`, `docs/...`). Never commit directly to `main`.
- Conventional commit subjects (`feat:`, `fix:`, `docs:`, `test:`, `build:`, `ci:`, `refactor:`). The body explains why.
- Do not push, tag or publish packages unless asked. Releases are tags created by a maintainer; publishing runs only in `.github/workflows/release.yml`, in the `nuget` environment that requires a reviewer; the API key is an environment secret. Never add API keys or secrets to the repository.
- Pin GitHub Actions to full commit SHAs with the version in a comment.

## Do not

- Do not scan assemblies, call `MakeGenericType`, or use `Activator`/`Expression` compilation on the dispatch path.
- Do not add `Thread.Sleep`, `Task.Delay` in tests for synchronization, or `GC.Collect` to make a test pass.
- Do not use FluentAssertions 8 or later (commercial licence) or MediatR 13 or later (RPL/commercial; benchmarks baseline MediatR 12.5.0, Apache-2.0).
- Do not suppress warnings to get a green build. Fix the cause or document the exception next to the suppression.
- Do not leave public stubs for features that are not built. A feature that is not built has no type, and its docs page says so.

## Acknowledgements and further guidance

The engineering and QA standards above draw on architecture, system design, testing strategy and code review practice, and on the Microsoft Learn documentation for .NET. Public references worth reading when working here, none of which are vendored into this repository:

- [dotnet/skills](https://github.com/dotnet/skills): .NET team skills for coding agents.
- [Principal engineer architect skill](https://mcpmarket.com/tools/skills/principal-engineer-architect): a published skill for architecture-level review.
- [.NET library guidance](https://learn.microsoft.com/dotnet/standard/library-guidance/): API design, versioning, nullable and AOT guidance.
