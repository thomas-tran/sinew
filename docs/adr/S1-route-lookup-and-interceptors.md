---
title: "S1: Route lookup by runtime type, no interceptors"
description: Decision to look up routes by runtime type instead of using C# interceptors.
type: design
area: dispatch
verified: 0e051d9
---

# S1: Route lookup by runtime type, no interceptors

::: info Status
Built. Tested on .NET 10 and .NET 11. The route lookup is implemented as decided. Not built: comparison benchmarks against Mediator and DispatchR, and the interceptor spike. Those were not re-checked.
:::

**Status:** Accepted for stage 1, provisional until the comparison benchmarks are recorded · **Spike:** S1 in the implementation plan

## Context

The plan asked whether dispatch should use generic static slots or C# interceptors, measured against MediatR, Mediator and DispatchR.

## Decision

Each message type gets one generated route class. The dispatcher finds it with one `FrozenDictionary<Type, Route>` lookup on `message.GetType()` and calls it through a generic interface. No interceptors, no static generic slots.

## Why

- A dictionary lookup keeps the call site plain C#. Interceptors rewrite call sites at compile time, need the call to be statically visible, and do not apply to calls through `IDispatcher` in library code or tests.
- On .NET 10.0.15 with an Intel Core i7-10700K, a no-behavior dispatch added roughly 38 to 52 ns over a direct call and allocated nothing (see the Performance section of `docs/engineering/stages.md`).

## What was not done

- Interceptors and generic static slots were not built, so there is no measured comparison with them. The decision rests on the design argument above and on meeting the 50 ns target with margin of a few nanoseconds.
- IDE responsiveness on a 500-handler solution was not measured.
- The Mediator and DispatchR baselines are in `benchmarks/baselines/README.md` and run, but no timings from a quiet machine are recorded yet.

## Revisit when

The no-behavior overhead grows past 50 ns on pinned hardware, or a user needs the last 10 to 20 ns and accepts interceptor limits.
