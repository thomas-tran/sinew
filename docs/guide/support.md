# Versions, support and changes

How Sinew is versioned, which versions get fixes, which .NET versions are supported and how to check what you installed. The rules are kept in [SUPPORT.md](https://github.com/thomas-tran/sinew/blob/develop/SUPPORT.md) in the repository, so this page stays short and does not repeat them.

::: warning Nothing is released yet
Sinew has no stable release. Builds so far are previews that were not published to NuGet, and the public API can change before 1.0. Until 1.0 only the latest commit of the default branch gets fixes.
:::

## What a version number means

Sinew follows Semantic Versioning, and every `Sinew.*` package has the same version. Within one major version, the public API of each package only grows. Removing or changing a public member, dropping a target framework or dropping read support for an old envelope or store schema version needs a new major version. The list of public members is in `PublicAPI.Shipped.txt` next to each project; the build fails when it differs from the code, and package validation fails a minor or patch pack that breaks it.

## Supported .NET versions

| Target | Supported |
|---|---|
| `net10.0` (LTS) | Yes |
| `net11.0` (STS) | Yes, with the same public API |
| `netstandard2.0` | `Sinew.Abstractions` only, for sharing message contracts |

A target framework is removed only in a major version and only after Microsoft ends its support. See [target frameworks](/introduction/target-frameworks) for how to set up a project.

## Read the changes before you upgrade

Every change that users can see is recorded in [CHANGELOG.md](https://github.com/thomas-tran/sinew/blob/develop/CHANGELOG.md), with an `Unreleased` section for what is built and not yet released. A deprecated member is marked `[Obsolete]` with the name of its replacement at least one minor version before a major version removes it.

## Check what you installed

Packages are not author-signed; nuget.org adds its own repository signature when a package is uploaded. The release workflow, which has not run yet, attests build provenance and writes an SPDX SBOM for each release. To verify a downloaded package against the attestation:

```text
gh attestation verify Sinew.<version>.nupkg --repo thomas-tran/sinew
```

This proves which workflow run built the file. It does not prove the code is free of vulnerabilities. Report a vulnerability as described in [SECURITY.md](https://github.com/thomas-tran/sinew/blob/develop/SECURITY.md), and read the [threat model](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/threat-model.md) to see what has been analysed and what has not been reviewed independently.
