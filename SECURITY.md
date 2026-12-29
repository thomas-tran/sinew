# Security policy

## Reporting a vulnerability

Please do not open a public issue for a security problem. Use GitHub's private vulnerability reporting for this repository (Security tab, "Report a vulnerability"). Include the affected version or commit, what an attacker can do, and steps to reproduce.

You will get an acknowledgement, and a fix or a mitigation plan, as quickly as the maintainers can manage; no response time is guaranteed while the project is in its early stages.

## Supported versions

Sinew 1.0.0 is the latest stable release, and 1.1.0-rc.1 is a release candidate. [SUPPORT.md](SUPPORT.md) has the full policy; the table is the short form.

| Version | Security fixes |
|---|---|
| Latest commit on `develop` | Yes. Every fix is made here first |
| Latest minor of the current major (1.x) on nuget.org | Bug fixes and security fixes. A published package is never changed, so upgrade to the release that has the fix |
| Older minors of the current major | None. Upgrade to the latest minor; a minor release does not break the public API |
| Previous major, once a 2.0 exists | Security fixes only, best effort, for 12 months after the next major ships |
| Release candidates (`-rc` versions) | None. Upgrade to the next candidate or stable release |

`develop` is the branch where all work and CI happen, and releases are tagged from it. `main` is the repository default branch. It takes merges from `develop` and gets no fixes of its own. [CHANGELOG.md](CHANGELOG.md) lists each release and, under "Security", what it fixes.

## Threat model and review status

[docs/engineering/threat-model.md](docs/engineering/threat-model.md) lists the assets, attackers, mitigations and residual risks per component, says which mitigations are covered by a test and which only exist as a design, and says what an independent reviewer should focus on. An outside review of the threat model and the code of `1.0.0-rc.1.3` was done in December 2026; its findings are fixed or recorded in the threat model. It was not a dedicated cryptography review.

## Supply chain

What the project does to protect what you install, and what it does not do:

- Packages are **not author-signed**. There is no code-signing certificate for 1.0. nuget.org adds its own repository signature when a package is uploaded.
- The release workflow, which runs only for `v*` tags, writes an SPDX SBOM and attests build provenance (GitHub artifact attestations, keyless) for the `.nupkg` and `.snupkg` files and the SBOM. Check a package file from the GitHub release with `gh attestation verify <file>.nupkg --repo thomas-tran/sinew`. The same package downloaded from nuget.org does not verify, because nuget.org adds its repository signature to the file.
- The same commit built twice must give identical assemblies (a CI check), restores are locked to the committed `packages.lock.json` files, actions are pinned to full commit SHAs, workflow tokens are read-only except where a job needs more, and every dependency's licence is checked by a test.
- Known vulnerabilities in dependencies: pull requests run dependency review, and a release stops before attestation when any dependency of the tagged commit, direct or transitive, has a known vulnerability on nuget.org. The nightly workflow runs the same check; GitHub runs scheduled workflows on the default branch, `main`.
- Not done: author certificate signing, and SLSA level claims beyond what the attestation records.

## What counts

Examples of in-scope issues: a way to dispatch to a protected route without passing the access guard, a caller identity that can be forged or swapped inside a scope, personal data written to logs or metrics, and a generator output that bypasses validation.

The access guard fails closed by design: a missing caller, caller kind, policy evaluator or route must deny or fail. A case where it allows instead is a vulnerability.
