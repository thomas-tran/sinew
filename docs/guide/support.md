---
title: "Versions, support and changes"
description: What a Sinew version number promises, which versions get fixes, which .NET versions are supported and how to check a package you installed.
type: reference
area: operations
verified: 5457b84
---

# Versions, support and changes

::: info Status
Policy, in force from the first release candidate, `1.0.0-rc.1` (published 2026-12-09 as a NuGet pre-release). Earlier builds (`0.0.0-preview.0.N`) were never pushed to NuGet. The public API of every package is recorded in `PublicAPI.Shipped.txt` and is frozen for the 1.0 line since `1.0.0-rc.1`: package validation fails a pack that removes or changes a member the latest candidate shipped, and additions are still allowed. Verified by: `SupportPolicyTests` (structure of the policy and changelog), `PublicApiFreezeTests`. Not verified: package signing (none; nuget.org adds a repository signature), and `gh attestation verify` against the published packages has not been run by us. The rules are kept in [SUPPORT.md](https://github.com/thomas-tran/sinew/blob/develop/SUPPORT.md); this page summarises them and does not replace them.
:::

## Versions

| Question | Answer today (before 1.0) | From 1.0 |
|---|---|---|
| Which versions get fixes? | Only the latest commit of the `develop` branch | Latest minor of the current major: bug and security fixes. Previous major: security fixes only, best effort, for 12 months after the next major ships |
| What can change? | The public API only grows (it is frozen since `1.0.0-rc.1`). Wire details, schemas and behaviour can still change between candidates; [CHANGELOG.md](https://github.com/thomas-tran/sinew/blob/develop/CHANGELOG.md) lists them | Public API only grows within a major version |
| Is there commercial support? | No | No. Help is through GitHub issues, best effort, with no response-time guarantee |
| Where do I report a vulnerability? | [SECURITY.md](https://github.com/thomas-tran/sinew/blob/develop/SECURITY.md), not an issue | Same |

Sinew follows Semantic Versioning, and every `Sinew.*` package has the same version (derived from the release tag by MinVer). Mixing versions in one application is not tested.

| Change | Version part |
|---|---|
| Removing or changing a public member; changing behaviour a caller can reasonably depend on; dropping a target framework; dropping read support for an envelope major version or a store schema version | Major |
| New features, new public members, a new target framework, a new analyzer that reports at Info or Warning | Minor |
| Bug fixes, performance work, documentation | Patch |

A new analyzer that reports an error on code that used to compile is a breaking change and ships only in a major version.

## How the API surface is enforced

| Mechanism | What it does |
|---|---|
| `PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt` next to each project | List every public member. The build errors `RS0016` and `RS0017` fail on any difference. `Sinew.Tool` has no library API and opts out. |
| Package validation | Compares a pack with the last published version, through the `SinewApiBaselineVersion` switch in `build/Packaging.props`. It names the latest published release candidate (`1.0.0-rc.2` today), so a pack fails when it removes or changes a member that candidate shipped. |
| One API for every target | Package validation checks the targets inside a package against each other. |

## Supported .NET versions

| Target | Supported |
|---|---|
| `net10.0` (LTS) | Yes |
| `net11.0` (STS) | Yes, with the same public API |
| `netstandard2.0` | `Sinew.Abstractions` only, for sharing message contracts |

A target framework is removed only in a major version and only after Microsoft ends its support. Native AOT and trimming are verified on `net10.0` and `net11.0` for the packages listed there. See [target frameworks](/introduction/target-frameworks).

## Upgrade notes

Every user-visible change is recorded in [CHANGELOG.md](https://github.com/thomas-tran/sinew/blob/develop/CHANGELOG.md) under `Unreleased` until the release that carries it. Before 1.0 there is no upgrade path between PostgreSQL schema versions: an older schema fails with a message that tells you to drop it. A deprecated member is marked `[Obsolete]` with the name of its replacement at least one minor version before a major version removes it. The `SNW91xx` deprecation diagnostics and an `Envelope:WriteVersion` setting are not built.

## Check what you installed

Packages are not author-signed. nuget.org adds its own repository signature on upload; `dotnet nuget verify` shows it. The release workflow attests build provenance for every `.nupkg`, `.snupkg` and the SPDX SBOM, and attaches the same files to the GitHub release.

The attestation covers the files as the workflow built them, which are the files on the GitHub release. Verify one of those:

```text
gh release download v<version> --repo thomas-tran/sinew --pattern Sinew.<version>.nupkg
gh attestation verify Sinew.<version>.nupkg --repo thomas-tran/sinew
```

`gh` needs a sign-in (`gh auth login`) to fetch the attestation. A package downloaded from nuget.org does not verify: nuget.org adds a `.signature.p7s` entry on upload, which changes the file's digest. To tie a nuget.org package to the attested one, compare their entries: apart from `.signature.p7s` they are identical.

`1.0.0-rc.1.3` is an exception: sixteen of its packages on nuget.org match no attestation. The cause is in the `1.0.0-rc.1.3` entry of the [changelog](https://github.com/thomas-tran/sinew/blob/develop/CHANGELOG.md).

This proves which workflow run built the file. It does not prove the code is free of vulnerabilities. The [threat model](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/threat-model.md) records what has been analysed and what the outside review of December 2026 found.

## Related

- [Supported .NET versions](/introduction/target-frameworks)
- [Stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md)
- [Versioning and compatibility design](/design/versioning-and-compatibility)
