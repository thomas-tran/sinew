# Dependency licence check

The licence rule for release is: runtime and shipped dependencies are MIT, Apache-2.0, BSD or MPL-2.0 (or Microsoft first-party packages under MIT-equivalent terms). Test-only tooling from Microsoft under its own licence is allowed, and each such package is listed in `build/licence-allowlist.json` with a justification. Nothing commercial, revenue-threshold or source-available is allowed anywhere. The owner accepted this wording on 2026-12-07. This page says how that is checked, what it found on 2026-12-07, and what it does not prove.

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
| `Npgsql` 10.0.4, 11.0.0 | PostgreSQL | `Sinew.Store.PostgreSql` | Yes | OSI-approved permissive licence in the BSD/MIT family. Allowlisted; the owner accepted it as BSD-family on 2026-12-07 |
| `Npgsql.EntityFrameworkCore.PostgreSQL` | PostgreSQL | EF Core tests, `EfCoreShop` | No | Same |
| `DispatchR.Mediator`, `.Abstractions` | None in the nuspec; MIT upstream | Benchmarks | No | Allowlisted after reading the upstream LICENSE |
| `Microsoft.Testing.Extensions.CodeCoverage` 18.12.0 | Microsoft Software License Terms (closed source, free to develop and test) | Every test project | No | Test-only Microsoft tooling under its own licence. Allowed by the rule above and allowlisted with a justification. Accepted by the owner on 2026-12-07 |
| `Microsoft.Data.SqlClient.SNI.runtime` | Microsoft Software License Terms | EF Core tests, `EfCoreShop` (through the SQL Server provider) | No | Test-only Microsoft binary. Allowed by the rule above and allowlisted. Accepted by the owner on 2026-12-07 |
| `Microsoft.Identity.Client.NativeInterop` | Microsoft Software License Terms | Same | No | Same |
| `Microsoft.NETCore.Platforms` 1.1.0, `NETStandard.Library` 2.0.3 | Legacy `licenseUrl` only; upstream repositories are MIT | netstandard2.0 targets | Build-time | Allowlisted |
| `System.Security.Cryptography.ProtectedData` 4.5.0 | Legacy `licenseUrl` only; upstream is MIT | Azure SDK transitive | Yes, as a transitive dependency of the Azure packages | Allowlisted |

The three Microsoft Software License Terms packages are test-time and sample-only. No package that consumers install depends on them, and none charges a fee. They are closed source, so they are not covered by the MIT, Apache-2.0, BSD and MPL-2.0 part of the rule. They are covered by its exception for test-only Microsoft tooling. The owner accepted that on 2026-12-07 and chose not to replace the coverage collector or drop the SQL Server provider, because replacing them would remove real verification (coverage, SQL Server) to satisfy a sentence.

Two checks are still open. First, the claim that no packed `.nupkg` depends on these packages comes from where they are referenced (tests and one sample); it was not checked against the packed nuspec files. Second, the release SBOM lists test-only packages too and shows their licence as `NOASSERTION`, so the release notes should say that closed-source Microsoft tooling is used in tests.

## Test-time images that are not packages

The Azure Service Bus emulator and the SQL Server container images are not NuGet packages, so `LicenceTests` never sees them. They are closed source. They are used only in opt-in tests and in CI jobs (`.github/workflows/emulator.yml` and the SQL Server container jobs), and nothing in a Sinew package ships or depends on them. The owner accepted their terms on 2026-12-07; `emulator.yml` records that by setting `SINEW_ACCEPT_SERVICEBUS_EMULATOR_EULA`. They are listed here because the rule above talks about dependencies, and an image is a test-time dependency that a reader would otherwise not find.

The Azure Cosmos DB emulator and the Azure Event Hubs emulator are closed source images too, and only tests use them. The owner accepted the terms of both on 2026-12-25 for local runs. The Event Hubs tests are skipped unless `SINEW_ACCEPT_EVENTHUBS_EMULATOR_EULA` is `Y`. The Cosmos DB image asks for no such statement, so its tests run wherever Docker runs, CI on Linux included, with its telemetry switched off.

## What it does not prove

- The check trusts the licence a package declares. A package can declare MIT and bundle code under another licence (some native binaries do). Nothing here scans package contents or third-party notices.
- Test-only and sample-only packages are checked by the same test, and the exception for test-only Microsoft tooling is the only one to the open-licence part of the rule. Only the shipped packages create obligations for consumers.
- It checks the lock files, which hold the resolved graph for the restored target frameworks. A package that is only pulled in on a runtime identifier that no lock file lists is not seen.
- It does not check vulnerabilities. `dependency-review.yml` does on pull requests, and `build/check-vulnerable-packages.sh` checks every package, direct and transitive, against nuget.org's advisory data in the release workflow (on the tagged commit, before attestation) and nightly. It reads the JSON report and fails when there is a vulnerable package or when the listing could not run. It was added on 2026-12-10, when GHSA-rqwp-67g9-2w53 (Microsoft.Extensions.Validation before 10.0.16) was published and restore's own audit did not report it.
- The SBOM that the release workflow writes lists the same packages with `NOASSERTION` as the licence, so it is not a licence report.
