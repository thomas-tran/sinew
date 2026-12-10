---
title: "Build from source"
description: For contributors. Clone the repository, build and test it, run the samples against the source projects and build the documentation.
type: guide
area: introduction
verified: 5457b84
---

# Build from source

This page is for contributors, and for running the samples against the source. To use Sinew in your own project, install the packages from NuGet instead: [getting started](/introduction/getting-started).

::: info Status
Built. `samples/GettingStarted` was run from a clone at `d7b8d31` on 2026-12-10, on Windows with the .NET 10 and .NET 11 SDKs, and printed the same output as the tutorial. The build and test commands are the ones CI runs. Not verified on this page: macOS.
:::

## Prerequisites

- Git.
- The .NET 10 SDK. `global.json` pins 10.0.100 with `rollForward: latestMajor`. Install the .NET 11 SDK as well to build and test `net11.0`; with only the .NET 10 SDK the projects build `net10.0` only.
- Docker, for the PostgreSQL integration tests and the Aspire sample.
- Node.js 22, for the documentation site.

## 1. Clone

```shell
git clone --branch develop https://github.com/thomas-tran/sinew.git
cd sinew
```

All work and CI happen on `develop`. The default branch, `main`, is not where changes are made.

## 2. Build and test

```shell
dotnet build -c Release
dotnet test --solution Sinew.slnx -c Release
```

The allocation gates run only in Release. A local restore rewrites `packages.lock.json` files when they differ; [CONTRIBUTING.md](https://github.com/thomas-tran/sinew/blob/develop/CONTRIBUTING.md#package-lock-files) says when to commit them.

## 3. Run the samples

```shell
dotnet run --project samples/GettingStarted -c Release
```

This is the program from the [tutorial](/introduction/getting-started), built against the source projects. It prints the same four lines.

The code on the guide pages is compiled in `samples/DocSamples` and run by `tests/DocSamples.Tests`:

```shell
dotnet test --project tests/DocSamples.Tests -c Release
```

Other samples in `samples/`:

| Sample | Shows |
|---|---|
| `GenericHandlers` | Open-generic handlers closed at build time, published with Native AOT |
| `OutboxShop` | An order and its event saved in one PostgreSQL transaction |
| `EfCoreShop` | The same flow through an EF Core `DbContext`, on SQL Server or PostgreSQL |
| `StorageQueuesShop` | The same flow over Azure Storage Queues, run on Azurite |
| `MessagingAot` | Native AOT checks of the messaging packages, including the consumer host with PostgreSQL and Storage Queues |
| `ShopApi` | ASP.NET Core endpoints, published with Native AOT in CI |
| `Migration.FromMediatR` | A MediatR program running on `Sinew.Compat.MediatR`; see its `README.md` |
| `AspireShop` | Several services and a saga under .NET Aspire. It uses the released packages from nuget.org, not the source; see the [Aspire shop guide](/guide/samples/aspire-shop) |

## 4. Reference the source from another project

To try an unreleased change in a project outside the repository, reference the projects instead of the package. The generator is referenced as an analyzer:

```xml
<ItemGroup>
  <ProjectReference Include="..\sinew\src\Sinew\Sinew.csproj" />
  <ProjectReference Include="..\sinew\src\Sinew.Generators\Sinew.Generators.csproj" ReferenceOutputAssembly="false" OutputItemType="Analyzer" />
  <ProjectReference Include="..\sinew\src\Sinew.Analyzers\Sinew.Analyzers.csproj" ReferenceOutputAssembly="false" OutputItemType="Analyzer" />
</ItemGroup>
```

A project reference does not import the package's build props, so `<SinewModuleName>` has no effect: the generated method is always named after the assembly.

## 5. Build the documentation

```shell
npm --prefix docs ci
npm --prefix docs run dev
```

Before you open a pull request that changes the docs, run `node docs/scripts/check-samples.mjs` and `npm --prefix docs run build`. The build fails on a dead link.

## Next steps

- [CONTRIBUTING.md](https://github.com/thomas-tran/sinew/blob/develop/CONTRIBUTING.md): lock files, package checks and pull requests.
- [Engineering standards](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/engineering-standards.md): the rules every change follows.
