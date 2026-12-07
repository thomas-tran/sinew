# Dependency licence check

Release gate 3 ([v1 plan](v1-plan.md)) requires that every dependency is MIT, Apache-2.0, BSD or MPL-2.0, and that none is commercial or source-available. This page says how that is checked, what it found on 2026-12-07, and what it does not prove.

## What runs

| Check | Where | Offline |
|---|---|---|
| `LicenceTests` in `tests/Sinew.Repository.Tests` | Every `dotnet test` run, so every CI build | Yes: reads the `.nuspec` files in the local NuGet cache (`NUGET_PACKAGES`, else `~/.nuget/packages`) |
| `dependency-review.yml` | Pull requests | No: GitHub's dependency graph; denies a fixed list of copyleft and source-available licences and fails on high-severity advisories. It does not catch a package with no licence data |

`LicenceTests` reads every `packages.lock.json` (all projects: `src`, `tests`, `samples`, `benchmarks`), so it covers transitive packages and both target frameworks. For each package it takes the licence from, in order: the nuspec `license` expression; the licence file named by the nuspec (matched against the MIT, Apache-2.0, BSD and MPL-2.0 texts, and against the markers of the commercial and source-available licences); the legacy `licenseUrl`. An SPDX expression passes when every `AND` operand and at least one `OR` operand is an allowed licence.

It fails when:

- a package has a licence that is not allowed and no entry in [`build/licence-allowlist.json`](https://github.com/thomas-tran/sinew/blob/develop/build/licence-allowlist.json);
- an allowlisted package now reports a different licence than the one the entry recorded (the entry is then stale and the licence must be read again);
- a licence file or URL carries a commercial or source-available marker (RPL, BUSL, SSPL, Elastic, PolyForm, Commons Clause, non-commercial). The allowlist is not consulted for these;
- `Directory.Packages.props` lists a package that no project resolves, or an allowlist entry has no justification or names a package nobody uses.

A package that is not in the NuGet cache is skipped on a developer machine (for example a `net11.0`-only version without the .NET 11 SDK) and fails the test in CI (`GITHUB_ACTIONS=true`), where both SDKs restore everything. The check never calls the network.

To add an exception, add an entry to `build/licence-allowlist.json` with the exact licence string the test printed and a justification that says what the licence is, where the package is used, and whether it ships. Prefer replacing the package.

## What it found (2026-12-07)

172 distinct packages, 234 id and version pairs. 198 declare MIT, 18 Apache-2.0, 1 BSD-3-Clause, 4 PostgreSQL; the rest declare their licence in a file or a legacy URL. All 234 were in the cache, so none was skipped. Ten ids needed an exception; none is a paid, revenue-threshold or source-available licence.

| Package | Licence found | Used by | Ships | Verdict |
|---|---|---|---|---|
| `Npgsql` 10.0.4, 11.0.0 | PostgreSQL | `Sinew.Store.PostgreSql` | Yes | OSI-approved permissive licence in the BSD/MIT family. Allowlisted; the owner has not yet confirmed it counts as BSD-equivalent |
| `Npgsql.EntityFrameworkCore.PostgreSQL` | PostgreSQL | EF Core tests, `EfCoreShop` | No | Same |
| `DispatchR.Mediator`, `.Abstractions` | None in the nuspec; MIT upstream | Benchmarks | No | Allowlisted after reading the upstream LICENSE |
| `Microsoft.Testing.Extensions.CodeCoverage` 18.12.0 | Microsoft Software License Terms (closed source, free to develop and test) | Every test project | No | **Does not meet the rule in `CLAUDE.md`.** Allowlisted pending an owner decision |
| `Microsoft.Data.SqlClient.SNI.runtime` | Microsoft Software License Terms | EF Core tests, `EfCoreShop` (through the SQL Server provider) | No | Allowlisted pending an owner decision |
| `Microsoft.Identity.Client.NativeInterop` | Microsoft Software License Terms | Same | No | Allowlisted pending an owner decision |
| `Microsoft.NETCore.Platforms` 1.1.0, `NETStandard.Library` 2.0.3 | Legacy `licenseUrl` only; upstream repositories are MIT | netstandard2.0 targets | Build-time | Allowlisted |
| `System.Security.Cryptography.ProtectedData` 4.5.0 | Legacy `licenseUrl` only; upstream is MIT | Azure SDK transitive | Yes, as a transitive dependency of the Azure packages | Allowlisted |

The three Microsoft Software License Terms packages are the open decision. They are test-time and sample-only, so no package that consumers install depends on them, and none charges a fee. They are closed source, so the rule "MIT, Apache-2.0, BSD, MPL-2.0 only" is not literally met. The owner either accepts that for test tooling, or replaces the coverage collector with an MIT one and drops the SQL Server provider from the tests.

## What it does not prove

- The check trusts the licence a package declares. A package can declare MIT and bundle code under another licence (some native binaries do). Nothing here scans package contents or third-party notices.
- Test-only and sample-only packages are held to the same rule here, as `CLAUDE.md` requires, but only the shipped packages create obligations for consumers.
- It checks the lock files, which hold the resolved graph for the restored target frameworks. A package that is only pulled in on a runtime identifier that no lock file lists is not seen.
- It does not check vulnerabilities. `dependency-review.yml` does on pull requests; a scheduled `dotnet list package --vulnerable` is not set up.
- The SBOM that the release workflow writes lists the same packages with `NOASSERTION` as the licence, so it is not a licence report.
