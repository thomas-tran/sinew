# Stage status

What is built, what is not, and where the code differs from the design. Updated with every change that moves something between the lists. The roadmap is in the [implementation plan](../architecture/Sinew-Implementation-Plan.md).

## Stage 1: local core (this repository state)

### Built and tested

| Area | What exists |
|---|---|
| Contracts (`Sinew.Abstractions`) | `ICommand`, `ICommand<T>`, `IQuery<T>`, `IEvent`, handlers, `IDispatcher`, `DispatchResult<T>`, `DispatchProblem`, `DispatchFailedException`, caller types, `[Access]`, `[PublishStrategy]` |
| Dispatcher and pipeline (`Sinew`) | Admission, access guard, validation, resource authorizer, struct-based behaviors, before/after/finally hooks, events (sequential and parallel), telemetry |
| Source generator | Handler discovery, one generated route per message, module registration, `[Use]` and `[assembly: ApplyBehavior]`, diagnostics `SNW0001`, `SNW0002`, `SNW0003`, `SNW0011`, `SNW0012` |
| `Sinew.Testing` | `TestHost`, `FakeDispatcher`, `TestCaller`, `MessageLog` |
| Sample | `samples/GettingStarted`, published with Native AOT |
| Benchmarks | `benchmarks/Sinew.Benchmarks`, with MediatR 12.5.0 listed for comparison |
| Repository | CI, CodeQL, dependency review, release workflow (not yet exercised), docs site build |

### Not built in stage 1

- `StreamAsync` and stream behaviors.
- Analyzers `SNW0101`, `SNW0102`, `SNW0201` and the code fixes. Only the five generator diagnostics above exist.
- MediatR compatibility shims (`IRequest<T>`, `ISender`, `IPipelineBehavior<,>`).
- The validation adapter over `Microsoft.Extensions.Validation`. Validation uses Sinew's own `IValidator<T>`.
- A generated `AddSinew()` that registers the modules of every referenced project. Each module is registered by calling its own `Add{Name}Module()`.
- An entry adapter that creates user callers (`Sinew.AspNetCore`). Outside tests, applications can only use `CallerContext.System(reason)`.
- Comparison benchmarks against Mediator and DispatchR, and the interceptor spike (S1).
- Compile-checking every code sample on the getting-started and handler pages in CI.
- Everything in stages 2 to 5: outbox, inbox, idempotency, sagas, transports, stores, scheduling, multi-tenancy, HTTP.

### Where code and design differ

The decisions taken while building are listed in [ASSUMPTIONS](../_authoring/ASSUMPTIONS.md) under "Implementation, stage 1". The ones readers are most likely to trip over:

- The getting-started page says you write no registration code. In stage 1 you call `AddSinew()` and one `Add{Name}Module()` per project.
- The pages describe a package set (`Sinew.AspNetCore`, `Sinew.Messaging`, stores, transports) that does not exist yet.

### Known limitations

Found by an independent review of this stage and not fixed. Each is a gap a user can hit; none is hidden by a test.

- **Events and base types from other assemblies.** A handler for a base type or interface that lives in another assembly is not attached to events declared there: the generator only sees events declared in, or named by a handler in, its own compilation. No diagnostic is reported.
- **`[Access]` on events is ignored.** Event routes are always internal, so any caller kind can publish.
- **Concurrent dispatches in one scope share one nesting counter.** Many `SendAsync` calls started at once in a single scope count towards `MaxNestingDepth` together, so a limit lower than the fan-out rejects some of them with `max-nesting-depth`. Parallel event handlers are not affected: they carry the depth into their child scope.
- **Explicit interface implementations.** A handler that implements `HandleAsync` only explicitly (`ValueTask<string> IQueryHandler<Q, string>.HandleAsync(...)`) makes the generated code fail to compile.
- **Result types are compared as text.** `ICommand<string?>` handled by `IQueryHandler<Q, string>`, or tuples that differ only in element names, report `SNW0001` although the compiler accepts them. After hooks match the result type exactly, not by base type.
- **Generator edge cases.** An invalid assembly-wide `[ApplyBehavior]` is dropped without `SNW0011`; behavior `new()` constraints are not checked; a derived record of a handled message reports `SNW0001`; handlers for abstract or interface messages produce a route nothing can call; the module name is only the last assembly segment, so `A.Core` and `B.Core` collide.
- **Incremental cache.** Source locations are part of the extracted facts, so adding a line above a handler in the same file re-runs planning and emission for the assembly. The emitted text does not change, so later compilation steps still use the cache.
- **Cancellation.** A finally hook receives the caller's cancelled token, so cleanup after cancellation is itself cancelled. Cancellation is tagged `outcome=error` in telemetry. Parallel publish throws an `AggregateException` where sequential throws the original exception.
- **Event publishing and callers.** An event with no handlers returns before the caller check, so publishing without a caller to an unhandled event succeeds.
- **Telemetry.** The metric tags are `route` and `outcome` while activity tags are `sinew.route` and `sinew.outcome`; `docs/reference/metrics.md` lists tags and an instrument that are not emitted; a `route-not-found` dispatch is not counted.
- **`HookResult.Stop` on a void command** needs a `Unit` argument. Passing `null` throws.
- **Dead members.** `CallerContext.Entry`, `CallerContext.Reason` and `RouteDescriptor.Kind` are stored and never read.
- **Test host.** `FakeDispatcher` returns `default` for messages nobody configured, which hides missing set-up. `TelemetryTests` filter by route and outcome but share the process with other tests; no flake was seen in 25 runs.

### Performance

Measured with `benchmarks/Sinew.Benchmarks` on .NET 10.0.15, Intel Core i7-10700K, one DI scope, a query that returns its argument. Results from one machine are indicative, not a guarantee.

| Case | Mean | Allocated per call |
|---|---|---|
| Direct call to a DI-resolved handler (baseline) | 26.5 ns | none |
| Sinew, no behaviors | about 170 ns | 24 B |
| Sinew, two behaviors | about 230 to 265 ns | 24 B |
| MediatR 12.5.0, two behaviors | about 140 ns | 608 B |

The 24 B is the message object that the benchmark creates for each call. The allocation gate (`AllocationTests`) measures the dispatcher itself and asserts 0 B.

**The design target is not met.** The target is at most 50 ns added over a direct call; Sinew adds about 145 ns with no behaviors and about 200 to 240 ns with two. In these runs MediatR was faster in wall-clock time even though it allocates about 25 times more. Collapsing nested async methods into fewer state machines cut a no-behavior dispatch from about 300 ns to about 170 ns; the remaining cost has not been profiled, and no explanation is claimed here. Closing the gap is the next performance task.

### Verification status

| Check | Status |
|---|---|
| Tests on `net10.0` | Pass (141 tests across three projects) |
| Tests on `net11.0` | **Not run.** No .NET 11 SDK was installed; the projects add `net11.0` automatically when it is |
| Native AOT publish and run | Passes on win-x64 with the sample. The Linux job in CI has not run yet |
| Coverage | At least 90% of lines and 85% of branches in each source assembly (see the [test plan](test-plan-stage-1.md)) |
| Package validation (`dotnet pack`) | Passed for the three packages after the review fixes |
| Release workflow | Written, never run. It needs a `nuget` environment with a required reviewer and a `NUGET_API_KEY` secret |

### Repository caveat

The local repository was initialised with the SHA-256 object format, which GitHub does not support. Pushing it to `github.com` is expected to fail, and GitHub-hosted tooling (including `actions/checkout`) cannot read such a repository. SourceLink is switched off for the same reason. If the remote must stay on GitHub, recreate the repository with the default SHA-1 format and move the commits across.
