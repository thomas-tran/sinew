---
title: "S4: The generator builds against Roslyn 5.0 and runs in the .NET 10 SDK"
description: Decision that the source generator builds against Roslyn 5.0 and runs in the .NET 10 SDK.
type: design
area: dispatch
verified: 0e051d9
---

# S4: The generator builds against Roslyn 5.0 and runs in the .NET 10 SDK

::: info Status
Built. Tested on .NET 10 and .NET 11. Not verified: the Visual Studio check named in the record.
:::

**Status:** Accepted, with the Visual Studio check still open · **Spike:** S4

## Decision

`Sinew.Generators` targets `netstandard2.0` and references `Microsoft.CodeAnalysis.CSharp` 5.0.0, the compiler version that ships in the .NET 10 SDK. It is packed into `analyzers/dotnet/cs` of the `Sinew` package by `build/Generator.targets`.

## Evidence

- The solution builds and all tests pass with the .NET 11 SDK for both `net10.0` and `net11.0`.
- A throwaway consumer project built from the packed packages generated `AddAlphaCoreModule()` and ran.
- The CI job `sdk10-compat` installs only a .NET 10 SDK, narrows `global.json` to that feature band, builds the sample, runs the generator tests, and fails if anything was built for `net11.0`. Its first result is the evidence; until it has run on `develop`, treat this as unverified.

## Not verified

Visual Studio 2026 and Rider were not tried. The incremental behavior (re-planning when a line shifts above a handler) is documented in `docs/engineering/stages.md`.
