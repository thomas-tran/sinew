---
title: "S2: Struct `Next` continues the behavior chain without allocating"
description: Decision to continue the behavior chain with a struct Next that does not allocate.
type: design
area: dispatch
verified: 0e051d9
---

# S2: Struct `Next` continues the behavior chain without allocating

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: the allocation gates in `tests/Sinew.Tests`. Not verified: Native AOT on .NET 11.
:::

**Status:** Accepted · **Spike:** S2

## Decision

A behavior receives `Next<TMessage, TResult>`, a readonly struct holding the route, the dispatch scope and the next stage index. `InvokeAsync` calls back into the generated route's `InvokeStage` switch. Stream queries use a `Func` instead (see ADR note below).

## Evidence

`tests/Sinew.Tests/AllocationTests.cs` measures a warm route with no behaviors, two behaviors and three behaviors over 20,000 dispatches each and asserts 0 bytes. The three-behavior test was added after the others and passed without any source change. To prove the gate can fail, the third behavior was temporarily made to allocate and the test reported 96 B per dispatch. The tests run on `net10.0` and `net11.0` (SDK 11.0.100).

## Limits

- The gate holds for behaviors that complete synchronously. A behavior that awaits something that does not finish synchronously allocates the state machine of that await; that is outside what the framework controls.
- Each behavior is resolved from the scope on every dispatch, which costs about 35 ns per behavior (see `docs/engineering/stages.md`). The cost is the DI lookup, not the chain.
- Stream behaviors take a `Func<TQuery, CancellationToken, IAsyncEnumerable<TItem>>`, which allocates a delegate per stage per stream. A stream lives for many items, so the one allocation is not on a hot path.
