# Benchmark baselines

This folder holds recorded results of `benchmarks/Sinew.Benchmarks` and the rules for producing them. A result is
only comparable to another one if both followed these rules and ran on the same hardware.

## What is compared

`DispatchBenchmarks` dispatches one query that returns its argument, inside one DI scope. Messages are created once
outside the timed call. Each library runs the case with no behaviors and with two pass-through behaviors.

| Library | Version | Notes |
|---|---|---|
| Direct call | none | A DI-resolved handler called directly. This is the baseline the ratio column uses. |
| Sinew | this repository | Source-generated routes; behaviors are listed with `[Use]` on the message. |
| MediatR | 12.5.0 | The last Apache-2.0 release. Open generic behaviors, constrained to a marker interface so only the two-behavior message gets them. |
| Mediator (martinothamar) | 3.0.2 | Source generated. Registered with `ServiceLifetime.Scoped` to match the others; its default is Singleton, which is faster and is what its documentation recommends. |
| DispatchR (hasanxdev) | 2.3.1 | Behaviors are closed over the one message, because DispatchR builds open generics with `MakeGenericType` and ignores constraints. Its handlers return `ValueTask<T>`, like Sinew's. |

Things that make the comparison approximate:

- The libraries differ in lifetime defaults and in how a behavior is chained (delegate, property, generated code).
  The benchmark aligns what it can; the table above lists what remains.
- Only the in-process request path is measured. Notifications, streaming and startup cost are not.
- Read the Allocated column as well as the mean: MediatR returns `Task<T>`, the others return `ValueTask<T>`.

## How to run

```powershell
dotnet run -c Release --project benchmarks/Sinew.Benchmarks -- --filter "*DispatchBenchmarks*" --memory
```

BenchmarkDotNet writes its reports to `BenchmarkDotNet.Artifacts/` in the working directory. Copy the summary table
and the environment header (CPU, OS, .NET runtime version) into a dated results file in this folder; do not edit the
numbers by hand.

`--job dry` runs every case once and is only a correctness check (it proves the cases build and dispatch); its
timings mean nothing and must not be recorded.

## Rules

1. **Quiet machine.** Close other applications and stop other builds, test runs and benchmarks first. A parallel
   build changes the mean by more than the differences being measured.
2. **Release only**, through `dotnet run -c Release`. Never run benchmarks from a Debug build or with a debugger
   attached.
3. **Pinned hardware for gates.** A result that gates a target in the design (the NFR numbers in
   `docs/architecture/Sinew-Architecture.md`) is taken on the same machine every time and is recorded with its CPU
   and runtime. Results from a developer laptop or a shared CI runner are indicative only.
4. **Read differences, not absolutes.** The direct-call baseline moves by several nanoseconds between runs. Run the
   suite at least three times and compare the added cost over the baseline; report the range, not the best run.
5. **Record the versions.** The library versions are pinned in `Directory.Packages.props`. Changing one means
   re-running every case, because the others may shift.
6. **Allocation is gated separately.** The 0 B claims are enforced by `tests/Sinew.Tests/AllocationTests.cs` in
   Release, not by these benchmarks.
