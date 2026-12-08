# Public API files

Every project under `src/` tracks its public surface in two files next to the project file:

- `PublicAPI.Shipped.txt`: the surface frozen for release. It holds the whole 1.0 surface from the API freeze
  (2026-12-08). Never edited by hand except by the release step below, or before the first release candidate is
  published, when nothing outside the repository can depend on it.
- `PublicAPI.Unshipped.txt`: everything added since the last release.

The `Microsoft.CodeAnalysis.PublicApiAnalyzers` package turns a difference into a build error: `RS0016` for a public
member that is not listed, `RS0017` for a listed member that no longer exists. CODEOWNERS routes changes to these files
to the platform owners, so adding a public member is always a reviewed act.

## Add or change a public member

1. Write the member and the test that needs it.
2. Build. Each `RS0016` names the exact line to add.
3. Paste the lines into `PublicAPI.Unshipped.txt` (or let the IDE code fix add them). Review each line; a line you did
   not expect means a member is more visible than intended.
4. Remove a member by deleting its line in the same change as its code (`RS0017` otherwise).

## Release

When a version ships, move the contents of `PublicAPI.Unshipped.txt` to `PublicAPI.Shipped.txt` and leave the first
file with only its `#nullable enable` header. After that, removing or changing a shipped line is a breaking change:
`EnablePackageValidation` in `build/Packaging.props` compares each package with the version named in
`SinewApiBaselineVersion` and fails the pack. That value is empty until a version is published; setting it after each
release is in `docs/engineering/release-mechanics.md`.

## Not tracked

`Sinew.Generators` (its output is the contract, pinned by snapshot tests) and test and benchmark projects set
`SinewTrackPublicApi=false`.
