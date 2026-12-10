# Support policy

This page says which versions of Sinew get fixes, what a version number promises, how deprecations and breaking changes are handled, and which .NET versions are supported. It is the policy for release gate 10 in [docs/engineering/v1-plan.md](docs/engineering/v1-plan.md). Release candidates of 1.0 are on NuGet. The 1.x rules below apply from 1.0.0; until then the pre-release rules apply.

## Where to get help

- A question or a bug that is not a vulnerability: open a GitHub issue. Include the package version, the target framework and a minimal reproduction.
- A security problem: do not open an issue. Follow [SECURITY.md](SECURITY.md).
- There is no commercial support and no response-time guarantee. The project is maintained on a best-effort basis.

## Versioning

Sinew follows [Semantic Versioning 2.0.0](https://semver.org/spec/v2.0.0.html). Every `Sinew.*` package ships with the same version number, derived from the release tag by MinVer, and mixing versions in one application is not tested.

| Change | Version part |
|---|---|
| Removing or changing a public member; changing behavior a caller can reasonably depend on; dropping a target framework; dropping read support for an envelope major version or a store schema version | Major |
| New features, new public members, a new target framework, a new analyzer that reports at Info or Warning | Minor |
| Bug fixes, performance work, documentation | Patch |

A new analyzer that reports an error on code that used to compile is a breaking change and ships only in a major version, unless it detects code that was already wrong at run time. The full design is in [docs/design/versioning-and-compatibility.md](docs/design/versioning-and-compatibility.md); where that page describes machinery that is not built (for example the startup schema-version window), this page states only what the repository enforces today.

### Before 1.0

- Versions before 1.0.0 are release candidates (`1.0.0-rc.N`) on NuGet. Earlier `0.0.0-preview.0.N` builds were never published.
- The public API is frozen for the 1.0 line since `1.0.0-rc.1`: a pack fails if it removes or changes a member that the latest candidate shipped. Wire, schema and behavior changes between candidates are listed in [CHANGELOG.md](CHANGELOG.md).
- Only the latest commit on `develop` receives fixes. `develop` is the branch where all work and CI happen; `main` is the repository default but is not maintained (see [SECURITY.md](SECURITY.md)).

## Which versions get fixes (from 1.0)

| Version | Fixes |
|---|---|
| Latest minor of the current major (for example 1.4.x) | Bug fixes and security fixes |
| Older minors of the current major | None. Upgrade to the latest minor; a minor release does not break the public API |
| Previous major (for example 1.x after 2.0 ships) | Security fixes only, for 12 months after the next major ships, or until Microsoft ends support for all of that major's target frameworks, whichever comes first |
| Preview and release-candidate builds | None. They are replaced by the next build |

The 12-month window is best effort. It starts when the next major ships. It depends on maintainer capacity, and the maintainers may change the window for a major that is not yet released. Nothing is owed until a 2.0 exists.

## Third-party types in the public API

Some packages expose types from other libraries on purpose: Azure SDK types in the Azure packages, Npgsql types in `Sinew.Store.PostgreSql`, and EF Core types in `Sinew.Store.EntityFrameworkCore`. A new major version of such a library is adopted in a Sinew major version, unless the old major stays supported by Sinew.

## Public API and breaking changes

The public surface of every package is listed in `PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt` next to the project file (see [build/public-api.md](build/public-api.md)).

- **Today (before `v1.0.0-rc.1`)**, the whole public surface is in `PublicAPI.Shipped.txt` and every `PublicAPI.Unshipped.txt` is empty, so the `Microsoft.CodeAnalysis.PublicApiAnalyzers` build errors `RS0016` and `RS0017` fail the build on any difference, and CODEOWNERS routes changes to those files to the maintainers. Nothing has been published, so until the owner tags and publishes the first release candidate the files can still be edited without a breaking-change cost. The [public API review](docs/engineering/public-api-review.md) records what was reviewed before the move.
- **After the first release candidate is published**, removing or changing a line of `PublicAPI.Shipped.txt` is a breaking change. Package validation is switched on against the last published version by setting `SinewApiBaselineVersion` in `build/Packaging.props` ([release mechanics](docs/engineering/release-mechanics.md)); there is no baseline before the first publish, because there is no earlier package. An addition goes in `PublicAPI.Unshipped.txt` and moves to `Shipped` with the release that carries it.
- **A breaking change** is made only in a new major version, with a note under "Changed" or "Removed" in [CHANGELOG.md](CHANGELOG.md) and a migration note. Package validation fails the pack for it in a minor or patch release.
- One public API on every target framework. Package validation checks the targets inside a package against each other.
- Types that generated code in consumer assemblies calls (`Sinew.Infrastructure`, marked `EditorBrowsable(Never)`) are public because they must be, and follow the same rules: code generated by version N keeps working against the core of version N and later within the same major.

## Deprecation

| Item | Announced | Removed |
|---|---|---|
| Public API member | `[Obsolete]` with a message that names the replacement, in a minor release, and an entry in the changelog | In the next major version at the earliest |
| Configuration key | The old key is still read and a startup warning names the new key | In the next major version at the earliest |
| Envelope major version | Release notes; readers accept their own major and the previous one | No earlier than the next package major after the two-phase rollout in the design page |
| Store schema object | Contract step announced in the release notes (expand, migrate, contract) | After every supported release has stopped using it |
| Target framework | Release notes when Microsoft announces its end of support | In the first major version after the end of support |
| Message contract version (your own contracts) | `[Obsolete]` on the old record; the manifest records it | When no message of that version can still arrive |

Not built yet: the `SNW91xx` deprecation diagnostic IDs and the `Envelope:WriteVersion` setting that the design page mentions. Until they exist, deprecations use a plain `[Obsolete]` message.

## Supported .NET versions

| Target | Status in Sinew | Microsoft support |
|---|---|---|
| `net10.0` (LTS) | Supported; runtime packages target it | Until November 2028 |
| `net11.0` (STS) | Supported; runtime packages target it with the identical public API | Until November 2028 |
| `netstandard2.0` | `Sinew.Abstractions` only: message interfaces and attributes, so contracts can be shared with older services | Not applicable |
| `net8.0`, `net9.0`, .NET Framework | Not targeted. Reference `Sinew.Abstractions` through `netstandard2.0` for contracts only | Outside Sinew's policy |
| `net12.0` | Added in a minor release after .NET 12 ships and the CI matrix passes | From its release |

The dates are Microsoft's; check the [.NET support policy](https://dotnet.microsoft.com/platform/support/policy/dotnet-core) for changes. The rules:

1. Runtime packages target `net10.0;net11.0`. The public API is the same on both, so moving a service between them needs no code change.
2. A target framework is removed only in a major version, and only after Microsoft ends support for it.
3. `Microsoft.Extensions.*` packages are 10.x on `net10.0` and 11.x on `net11.0`.
4. The source generator is built against the Roslyn that ships in the .NET 10 SDK, so it loads in the .NET 10 and later SDKs. The Roslyn baseline moves only in a major version.
5. Both target frameworks are built and tested in CI. A claim that something works on `net11.0` needs a run with the .NET 11 SDK; Native AOT and trimming are verified on both, for the packages that claim them (see [docs/engineering/stages.md](docs/engineering/stages.md)).

## Wire format and stored data

Messages in flight outlive deployments, so compatibility is stated separately from package versions:

- Every release reads the envelope versions of its own major and the previous major. Envelope version 1 is the current format and is covered by golden-file tests; it was still changed in place before any release.
- Store schemas have their own integer versions per component. A store refuses a schema it does not understand with a message that says what to do. Until 1.0 there is no upgrade path between schema versions; after 1.0, changes follow expand, migrate, contract.

## Package integrity

Packages are not author-signed. There is no code-signing certificate for 1.0: this is an open-source project and the owner decided against holding one. What a consumer can rely on instead:

- nuget.org signs every package it hosts with its repository signature on upload. `dotnet nuget verify` shows it. That proves the package came from nuget.org, not who built it.
- The release workflow attests build provenance for every `.nupkg`, `.snupkg` and the SBOM with GitHub artifact attestations (keyless, signed with the workflow's OIDC identity and recorded by GitHub). The attested files are the ones attached to the GitHub release: download one with `gh release download v<version> --repo thomas-tran/sinew --pattern Sinew.<version>.nupkg` and check it with `gh attestation verify Sinew.<version>.nupkg --repo thomas-tran/sinew`. A package downloaded from nuget.org does not verify, because nuget.org adds `.signature.p7s` and so changes the file; apart from that entry its contents are identical to the release file (except in `1.0.0-rc.1.3`, see [the support page](docs/guide/support.md#check-what-you-installed)).
- An SPDX SBOM is attached to each GitHub release.
- The same commit built twice gives byte-identical assemblies (a CI check on every pull request), actions are pinned to commit SHAs, and restores are locked to the committed lock files.

Author certificate signing (`dotnet nuget sign` with an organisation or individual code-signing certificate) is an optional later step. It needs a certificate that the owner buys and holds; there is no workflow code for it and no secret for it in this repository. Provenance attestation, SBOM, locked restore and pinned actions cover what the release workflow can do without one.
