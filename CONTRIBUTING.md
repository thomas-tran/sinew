# Contributing

Thank you for helping. This page is the short version; `docs/engineering/engineering-standards.md` holds the full engineering and QA standards and applies to human contributors too.

## Before you start

1. Read the design page for the area you are changing (`docs/design`). If the code and the design disagree, open an issue instead of picking one silently.
2. Open an issue for anything beyond a small fix, so the approach is agreed before you write code.

## Build and test

```powershell
dotnet build -c Release
dotnet test --solution Sinew.slnx -c Release
```

The allocation gates run only in Release. With only the .NET 10 SDK installed the projects build for `net10.0`; CI also builds `net11.0`.

## Package lock files

Every project commits a `packages.lock.json` (`RestorePackagesWithLockFile` is on for the whole repository), so a restore resolves the same package graph on every machine and a transitive update cannot slip in unreviewed. CI restores in locked mode (`RestoreLockedMode`, set when `GITHUB_ACTIONS` is `true` and the .NET 11 SDK is installed): a restore that would change a lock file fails with `NU1004`. A normal local restore is not locked and rewrites the file.

Update the lock files after any change to a `PackageReference`, to `Directory.Packages.props`, to a target framework or to a runtime identifier:

```powershell
dotnet restore Sinew.slnx --force-evaluate
git diff --stat -- "**/packages.lock.json"    # review: only the packages you meant to change
```

Commit the changed lock files in the same commit as the change that needs them.

- **Install both SDKs first.** The lock files hold the `net10.0` and the `net11.0` graph. With only the .NET 10 SDK installed a restore rewrites the files without the `net11.0` section; discard that with `git checkout -- "**/packages.lock.json"` and do not commit it. `LockFileTests` fails if a multi-targeted project's lock file has no `net11.0` section.
- **Native AOT samples** list `RuntimeIdentifiers` (`linux-x64;win-x64`) so their lock files also record those runtime graphs. Publish them without `-r`: a runtime identifier on the command line reaches every referenced project, whose lock files do not have it, and the locked restore fails. The SDK picks the current platform for `PublishAot` on its own.
- To take a security update, raise the version in `Directory.Packages.props` (or add a pin for a transitive package), run the restore above and commit both.
- A lock file pins versions and content hashes. It does not replace `dependency-review.yml`, which checks licences and advisories on the pull request.

## Checking the packages

CI packs every package, packs again from a clean tree and checks the result without publishing anything. To run the same checks locally:

```powershell
dotnet pack Sinew.slnx -c Release -o artifacts/packages
$env:SINEW_PACKAGES_DIR = "artifacts/packages"
dotnet test --project tests/Sinew.Repository.Tests -c Release
```

Set `SINEW_PACKAGES_DIR_REPEAT` to a second pack of the same commit (after deleting every `bin` and `obj` folder, with `GITHUB_ACTIONS=true` in both packs) to compare the assemblies. Without the variable the package tests skip and only the project-file checks run.

## Checking dependency licences

`LicenceTests` (in `tests/Sinew.Repository.Tests`) reads the licence of every package in the lock files from the NuGet cache and fails on anything that is not MIT, Apache-2.0, BSD or MPL-2.0 unless `build/licence-allowlist.json` records a justified exception. The rule: runtime and shipped dependencies are MIT, Apache-2.0, BSD or MPL-2.0 (or Microsoft first-party under MIT-equivalent terms). Test-only tooling from Microsoft under its own licence is allowed and listed with a justification. Nothing commercial or source-available is allowed anywhere. Run `dotnet restore Sinew.slnx` first. Details and the current findings: [docs/engineering/dependency-licences.md](docs/engineering/dependency-licences.md).

## What runs when

A push that changes only documentation (`docs/**`, any `*.md` file, `LICENSE`) skips the build and test matrix and CodeQL. The Docs workflow runs instead: the docs build, the sample check and the repository text checks (README, changelog, support policy, sidebar). A change to any other file runs everything. If you ever require checks on pull requests, remember that a workflow skipped by path filters leaves its required check pending, so use a combined status job first.

## Pull requests

- One concern per pull request, with tests that fail without the change.
- Public API changes update the `PublicAPI.Unshipped.txt` file and the docs page that describes the behaviour.
- Keep the build warning-free. Fix a warning; suppress it only with a comment that names the guarantee.
- Code follows the clean-code section of `docs/engineering/engineering-standards.md`: small methods, intention-revealing names, comments that explain why.
- Generator output changes update the snapshots: run the generator tests with `SINEW_UPDATE_SNAPSHOTS=1` and review the diff.

## Commits

Write the subject in the imperative and under 72 characters. Explain why in the body when it is not obvious.

## Conduct and security

Be respectful; see [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md). Report vulnerabilities privately as described in [SECURITY.md](SECURITY.md), not in public issues.
