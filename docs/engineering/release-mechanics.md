---
title: Release mechanics
description: How the public API freeze and the package validation baseline are set up, and the steps the maintainer follows at each release.
type: operations
area: operations
verified: 9527a57
---

# Release mechanics

This page covers the two build-level controls that keep the public API from breaking by accident: the `PublicAPI.*.txt` files and package validation against a baseline. It also has the checklist to follow before each tag. The one-time publishing setup (nuget.org account, prefix reservation, environment, first release candidate) is in [item 11 of the 1.0 decisions](v1-decisions.md); this page does not repeat it.

## Where things stand

- `PublicAPI.Shipped.txt` holds the public surface that has been released, and `PublicAPI.Unshipped.txt` what was added since. The analyzers `RS0016` (a public member that is not listed) and `RS0017` (a listed member that no longer exists) fail the build on any difference.
- Release candidates of 1.0 are on nuget.org (the first, `1.0.0-rc.1`, on 2026-12-09), so removing or changing a line of `Shipped` is a breaking change.
- `EnablePackageValidation` is on for every package (`build/Packaging.props`). It checks that the target frameworks inside one package expose the same API, and compares each package with the baseline.
- The baseline is a switch, `SinewApiBaselineVersion` in `build/Packaging.props`, set to the last published version. `PackageValidationBaselineVersion` (the SDK property) is derived from it in that one place and nowhere else.

## The two files, in one change

A public API change is two edits in one commit: the code and a line in `PublicAPI.Unshipped.txt` (the build tells you the exact line). At each release the lines in `Unshipped` move to `Shipped` and `Unshipped` goes back to the header. [`build/public-api.md`](../../build/public-api.md) has the day-to-day procedure. `PublicApiFreezeTests` checks that every `Shipped` file starts with the header and that no line is in both files.

## Before tagging a release

Do these on `develop` and commit them before you tag. `<version>` is the new version, for example `1.0.0-rc.2`.

1. **Public API files.** Move the lines of every `PublicAPI.Unshipped.txt` to its `PublicAPI.Shipped.txt`.
2. **Getting started tutorial.** Put `<version>` in [`docs/introduction/getting-started.md`](../introduction/getting-started.md): the `dotnet add package Sinew` line, the project file block, the status box and the troubleshooting table. Then run the tutorial from an empty folder outside the repository against a local pack of the release commit, and replace the output on the page if it changed:

   ```powershell
   dotnet pack Sinew.slnx -c Release -o <scratch>/feed -p:MinVerVersionOverride=<version>
   ```

   In the scratch folder, use a `nuget.config` with `<clear />`, the `feed` folder and nuget.org as sources, and set `NUGET_PACKAGES` to an empty folder, so the real cache never holds this build. After the publish, run the tutorial once more against nuget.org.
3. **`build/nuget-readme.md`.** Every package carries it, and nuget.org cannot change it afterwards. Check that the install line and the Status section fit the release; a stable version needs no `--prerelease`.
4. **`SECURITY.md`.** The supported-versions table matches the release. At 1.0.0 it changes from the release-candidate rows to the policy in `SUPPORT.md`.
5. **`README.md`.** The status badge, the "Try it" commands and "Status and limits" name `<version>`.
6. **`CHANGELOG.md`.** Move the entries under `## [Unreleased]` to a new `## [<version>] - <yyyy-mm-dd>` section with the release date. Keep an empty `## [Unreleased]` above it; `SupportPolicyTests` requires it.
7. **`release-notes/v<version>.md`.** Write it from that changelog section. The release workflow uses it as the GitHub release description, and generates one from the commits when the file is missing.
8. **Other copies.** Run `git grep -n "<previous version>"` and update each copy that describes the current release. Leave history alone: changelog sections, release notes and notes about earlier releases.
9. **Tag.** Do the [dry run](#dry-run-of-the-release-workflow) if the workflow changed since the last release. Then tag a commit of `develop` and push the tag; the workflow refuses a tag that is not on `develop`:

   ```powershell
   git tag v<version> <commit>
   git push origin v<version>
   ```

After the publish, set the baseline as described in the next section.

## Setting the baseline after a release

Do this after the version is visible on nuget.org (indexing can take a while), because the next pack downloads it.

1. Open `build/Packaging.props` and put the published version in the empty element:

   ```xml
   <SinewApiBaselineVersion>1.0.0-rc.1</SinewApiBaselineVersion>
   ```

   The version must exist on the feed for every package that is packed. It may be a prerelease.
2. Commit it on its own (`build: validate packages against 1.0.0-rc.1`).
3. Move the AspireShop sample to the new version too: set `SinewSampleVersion` in `Directory.Packages.props`, then regenerate every lock file with one solution restore, not one project at a time, and with an empty package cache so that only nuget.org supplies the packages:

   ```powershell
   $env:NUGET_PACKAGES = "$env:TEMP\sinew-restore"
   dotnet restore Sinew.slnx --force-evaluate
   $env:GITHUB_ACTIONS = "true"; dotnet restore Sinew.slnx
   ```

   The second restore is what CI runs (locked mode) and must succeed. `AspireShop.Tests` does not reference a Sinew project, so the pinned version cannot change how it resolves; keep it that way (it builds the tool from source in `SinewTool.cs` instead). Commit the lock files with the version.
4. From then on `dotnet pack` fails with an `error CP0002` (or `CP0001`, `CP0003` and so on) when a package removes or changes a public API that the baseline has. Package validation compares the assemblies, so it also catches a change that the `PublicAPI` files were edited to allow. `PublicApiFreezeTests` checks that the value is empty or a plausible version and that no project sets a different one.

Suggested sequence for 1.0:

| After this is published | Set `SinewApiBaselineVersion` to | Why |
|---|---|---|
| nothing yet | empty | There is no earlier package. `rc.1` is validated only across target frameworks |
| `1.0.0-rc.1` | `1.0.0-rc.1` | Release gate 1 says package validation is enabled against rc.1; `rc.2` and `1.0.0` must not break it |
| `1.0.0-rc.2` | `1.0.0-rc.2` | The first version with `Sinew.Transport.RabbitMq`. Remove the empty `PackageValidationBaselineVersion` line from its project in the same commit, so the package is validated from then on |
| `1.0.0` | `1.0.0` | The 1.x line must not break 1.0 |
| each later release `1.x.y` | `1.x.y` | Compare with the last release, so a break of an API added in 1.2 is caught in 1.3, which a fixed `1.0.0` baseline would miss |

The steps are the same each time: publish, wait for the index, change the one value, commit.

### Trying it without editing a file

A command-line value wins over the file:

```powershell
dotnet pack src/Sinew.Validation -c Release -p:SinewApiBaselineVersion=1.0.0
```

This restores that version of every package in the project's graph from nuget.org and compares. It only works for a version that exists.

### A package that was not in the baseline

A package added after the baseline version was published has nothing to compare with, and its restore fails with `NU1101` for the missing baseline package. Clear the baseline in that project until the package's first release has been published:

```xml
<PackageValidationBaselineVersion></PackageValidationBaselineVersion>
```

Remove the line when the package is published, and let the next release validate against it. The project property is evaluated after `build/Packaging.props`, so an empty value wins. `Projects_and_other_props_never_set_a_baseline_version` allows an empty value there and nothing else.

### A deliberate break (a new major version)

Package validation exists to stop this. For `2.0.0`: change the code and the `PublicAPI` files, set `SinewApiBaselineVersion` to empty for the `2.0.0` pack, write the migration note and the CHANGELOG entry, and set the baseline to `2.0.0` after it is published. Do not use `ApiCompatGenerateSuppressionFile` to silence a break in a minor or patch release.

## What was verified, and what was not

Verified on 2026-12-08, on a local feed (no package of Sinew exists on nuget.org):

- With `-p:SinewApiBaselineVersion=1.0.0` and `Sinew.Validation`, `Sinew.Abstractions` and `Sinew` packed as `1.0.0` into a folder feed, a `1.1.0` pack of `Sinew.Validation` restored the baseline and passed.
- After renaming a public method (and writing the `*REMOVED*` line so the analyzers allowed it), the same pack failed with `CP0002` for `net10.0` and for `net11.0`. Without the baseline the same pack succeeded.
- Restore with `ContinuousIntegrationBuild=true` (locked mode) and the baseline set did not change any `packages.lock.json`, and `dotnet pack --no-build`, which is how `release.yml` packs, still ran the validation.
- Clearing the baseline in a project makes `PackageValidationBaselineVersion` empty for it (checked by evaluating the property).

To reproduce the local test without touching the global NuGet cache, set `NUGET_PACKAGES` to a scratch folder, pack the packages as `1.0.0` into a folder feed with `-p:MinVerVersionOverride=1.0.0`, and pass a `nuget.config` through `-p:RestoreConfigFile` that adds the folder as a source and maps `Sinew` and `Sinew.*` to it (the repository `nuget.config` maps everything to nuget.org, so an extra source is ignored without a mapping). Never restore a fake `1.0.0` into the real cache: it would shadow the real package for later builds on that machine.

Not verified:

- Only `Sinew.Validation` was compared against a baseline. The other 15 packages with API files use the same property, but none was packed against a baseline.
- `Sinew.Tool` (a .NET tool, no `lib` folder) and the analyzer and generator assemblies inside the `Sinew` package (under `analyzers/`) were not exercised. Package validation compares `lib` and `ref` assemblies; whether it says anything about those folders was not checked.
- Nothing was run against nuget.org: there is no published package, and the first real use will also be the first time `release.yml` runs with a baseline.
- Package validation does not cover the wire format (golden files), the store schema version or the metric and activity names. They have their own tests and rules ([SUPPORT.md](../../SUPPORT.md)).

## Dry run of the release workflow

Before the first real tag, run the workflow by hand: Actions, Release, Run workflow, on the branch you intend to release from. A manual run does the branch check, the build, all tests, the pack, the package checks and the SBOM, and uploads the packages and the SBOM as workflow artifacts. It then stops. The `attest` and `publish` jobs have the condition `github.ref_type == 'tag'`, so a manual run cannot write an attestation, push to NuGet or create a GitHub release; a test in `WorkflowTests` fails if either condition is removed. Packages from a dry run have a MinVer preview version and the SBOM version `0.0.0-dryrun`.

A dry run does not exercise attestation, the `nuget` environment approval or the push. Those run for the first time on the first real tag, so check the environment settings (the required reviewer on `nuget`) and the nuget.org trusted-publishing policy before tagging. Publishing uses trusted publishing, so there is no API key secret. A new policy is temporary until a publish succeeds with it; if it expires before the first tag, use **Activate for 7 days** on nuget.org again.

## When a release stops part way

Do not move a tag and run the release again once any package of that version is on nuget.org. Publishing skips a version that nuget.org already has, so the packages from the first run stay, while the GitHub release and the attestation come from the last run. That happened with `1.0.0-rc.1.3`: the tag moved from `237b444` to `050909f`, and 16 of the 17 packages on nuget.org are from `237b444` and match no attestation ([stages](stages.md#production-hardening)). Fix the cause and release the next version instead, as `1.0.0-rc.1.3` did for `1.0.0-rc.1.2`.

The workflow enforces this. `build/check-published-commit.sh` reads the repository commit from the nuspec of each package nuget.org already has at this version and fails when it is not the commit this run built: in the `test` job, before anything is attested, and again in `publish`, before the NuGet key is fetched. A package that nuget.org already has from this same commit (a re-run after a failed push) is not pushed again. The push has no `--skip-duplicate`, so a duplicate that appears after the check is refused instead of skipped. Run against the `1.0.0-rc.1.3` release files, the script flags the 16 packages from `237b444` and passes `Sinew.Compat.MediatR`.
