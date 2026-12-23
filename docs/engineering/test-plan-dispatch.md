# Test plan: local dispatch

This plan covers the dispatcher and pipeline, the source generator, `Sinew.Testing` and the samples (the first stage built). The messaging, store and transport tests are described in the [testing strategy](/design/testing-strategy) and in [stage status](stages.md). Strategy for the whole framework is in [testing strategy](/design/testing-strategy); this page says what is tested now, how, and what is not.

## What can go wrong, and how it is tested

| Risk | Test type | Where |
|---|---|---|
| A protected route runs for a caller that must be denied (no caller, wrong kind, no evaluator, policy refuses) | Example tests for each denial, plus a property test over caller kind × policy × validity | `AccessTests`, `PropertyTests` |
| Validation or resource authorization is skipped or reordered | Pipeline-order tests with a call log | `PipelineTests`, `AccessTests` |
| A hook or behavior changes the result, swallows a failure or leaks a failure kind | Hook and behavior tests, including a failing finally hook | `HookTests`, `PipelineTests`, `FailureTests` |
| Expected failures become exceptions, or unexpected ones are hidden | `Send` versus `TrySend` tests for every failure kind; cancellation is never mapped to an error | `FailureTests` |
| State leaks between calls in one scope, or between scopes | Property test over random call sequences; scope-isolation tests | `PropertyTests`, `CallerTests` |
| A recursive handler never stops | Nesting-depth test | `FailureTests` |
| An expired deadline still does work | Admission tests with a fake clock | `FailureTests` |
| The hot path allocates | Allocation gates (Release only, 0 B asserted) | `AllocationTests` |
| Telemetry costs something when nobody listens, or labels are wrong | Listener-based tests for activity tags and the duration histogram. Listeners see the whole process, so these tests dispatch routes (`MeasureStockLevel`, `ExplodeOnPurpose`) that no other test uses | `TelemetryTests` |
| Event handlers run in the wrong order, twice, or lose a failure | Sequential and parallel strategy tests, polymorphic handler test, double-registration test | `EventTests`, `RegistrationTests` |
| Generated code does not compile, or silently changes shape | Snapshot tests of emitted code; every valid scenario is compiled with zero errors | `EmissionTests`, `DiagnosticTests` |
| A misuse is not reported at build time | One test per diagnostic (`SNW0001` to `SNW0009`, `SNW0011`, `SNW0012`, `SNW0016` to `SNW0018`) | `DiagnosticTests`, `BatchHandlerTests` |
| The generator redoes work on every keystroke | Incrementality tests with tracked pipeline steps | `IncrementalityTests` |
| The generator output depends on run order | Determinism test | `EmissionTests` |
| The test host or fake dispatcher misleads test authors | Tests that use them the way the documentation shows | `Sinew.Testing.Tests` |
| Native AOT breaks | Publish the sample with Native AOT and run it | `samples/GettingStarted`, CI job `native-aot` |

## Test types and tools

- **Unit and integration:** xUnit v3 on Microsoft.Testing.Platform. Integration tests use the real container, the real generator output and no mocks; fakes are limited to the clock (`FakeTimeProvider`) and a policy evaluator.
- **Property-based:** CsCheck with fixed seeds, so a failure reproduces from the seed in the test.
- **Snapshot:** emitted source is compared with `Snapshots/*.verified.txt`. Set `SINEW_UPDATE_SNAPSHOTS=1` to rewrite them after an intended change and review the diff.
- **Allocation gate:** `GC.GetAllocatedBytesForCurrentThread` around a warmed loop, asserting exactly 0 bytes. It runs only in Release, in a collection shared with the telemetry tests because an attached listener makes recording allocate.
- **Coverage:** `Microsoft.Testing.Extensions.CodeCoverage`; pass `--coverage` to `dotnet test`.

## Targets and current result

| Measure | Target | Result when this plan was written |
|---|---|---|
| Line coverage, per source assembly | 90% | Sinew 96.0%, Sinew.Abstractions 93.8%, Sinew.Generators 97.3%, Sinew.Testing 98.9% |
| Branch coverage, per source assembly | 85% | Sinew 89.9%, Sinew.Abstractions 92.9%, Sinew.Generators 86.5%, Sinew.Testing 100% |
| Allocation on a warmed local dispatch (no behaviors, two behaviors, `TrySend`, denied `TrySend`) | 0 B | 0 B on `net10.0` |
| Added latency over a direct call | at most 50 ns | Met for no behaviors (about 38 to 52 ns on one machine); not met with behaviors; see [stage status](/engineering/stages) |

## Not covered yet

- **`net11.0` coverage figures.** The tests run on `net10.0` and `net11.0` in CI, on Linux and Windows. The coverage figures above were taken on `net10.0` when this plan was written.
- **Concurrency stress.** Parallel event handlers are tested for correctness, not under load or with a deterministic scheduler.
- **Performance regression gate.** The benchmark exists and is run by hand; CI does not compare results.
- **Mutation testing.** Not run. Coverage shows lines executed, not that assertions would catch a change.
- **Messaging, stores and transports.** Their conformance kits and failure tests are listed in the testing strategy and in [stage status](stages.md); this plan covers only local dispatch.

## How to run

```powershell
dotnet test --solution Sinew.slnx -c Release
dotnet test --project tests/Sinew.Tests -c Release --coverage
$env:SINEW_UPDATE_SNAPSHOTS = "1"; dotnet test --project tests/Sinew.Generators.Tests -c Release; Remove-Item Env:SINEW_UPDATE_SNAPSHOTS
```
