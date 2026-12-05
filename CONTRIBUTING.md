# Contributing

Thank you for helping. This page is the short version; `CLAUDE.md` holds the full engineering and QA standards and applies to human contributors too.

## Before you start

1. Read the design page for the area you are changing (`docs/design`). If the code and the design disagree, open an issue instead of picking one silently.
2. Open an issue for anything beyond a small fix, so the approach is agreed before you write code.

## Build and test

```powershell
dotnet build -c Release
dotnet test --solution Sinew.slnx -c Release
```

The allocation gates run only in Release. With only the .NET 10 SDK installed the projects build for `net10.0`; CI also builds `net11.0`.

## Pull requests

- One concern per pull request, with tests that fail without the change.
- Public API changes update the `PublicAPI.Unshipped.txt` file and the docs page that describes the behaviour.
- Keep the build warning-free. Fix a warning; suppress it only with a comment that names the guarantee.
- Code follows the clean-code section of `CLAUDE.md`: small methods, intention-revealing names, comments that explain why.
- Generator output changes update the snapshots: run the generator tests with `SINEW_UPDATE_SNAPSHOTS=1` and review the diff.

## Commits

Write the subject in the imperative and under 72 characters. Explain why in the body when it is not obvious.

## Conduct and security

Be respectful; see [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md). Report vulnerabilities privately as described in [SECURITY.md](SECURITY.md), not in public issues.
