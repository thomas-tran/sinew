# Security policy

## Reporting a vulnerability

Please do not open a public issue for a security problem. Use GitHub's private vulnerability reporting for this repository (Security tab, "Report a vulnerability"). Include the affected version or commit, what an attacker can do, and steps to reproduce.

You will get an acknowledgement, and a fix or a mitigation plan, as quickly as the maintainers can manage; no response time is guaranteed while the project is in its early stages.

## Supported versions

Sinew has no stable release yet. Only the latest commit on `develop` receives fixes. `develop` is the branch where all work and CI happen. The `main` branch is the repository default but holds only the initial commit and is not maintained; the release branch will be named when 1.0 is prepared. The rules that apply from 1.0 (which versions get security fixes, and for how long) are in [SUPPORT.md](SUPPORT.md).

## Threat model and review status

[docs/engineering/threat-model.md](docs/engineering/threat-model.md) lists the assets, attackers, mitigations and residual risks per component, says which mitigations are covered by a test and which only exist as a design, and says what an independent reviewer should focus on. No independent security review has been done.

## Supply chain

What the project does to protect what you install, and what it does not do:

- Packages are **not author-signed**. There is no code-signing certificate for 1.0. nuget.org adds its own repository signature when a package is uploaded.
- The release workflow, which runs only for `v*` tags, writes an SPDX SBOM and attests build provenance (GitHub artifact attestations, keyless) for the `.nupkg` and `.snupkg` files and the SBOM. Check a package file from the GitHub release with `gh attestation verify <file>.nupkg --repo thomas-tran/sinew`. The same package downloaded from nuget.org does not verify, because nuget.org adds its repository signature to the file.
- The same commit built twice must give identical assemblies (a CI check), restores are locked to the committed `packages.lock.json` files, actions are pinned to full commit SHAs, workflow tokens are read-only except where a job needs more, and every dependency's licence is checked by a test.
- Not done: author certificate signing, SLSA level claims beyond what the attestation records, and a scheduled vulnerability scan of dependencies (pull requests run dependency review).

## What counts

Examples of in-scope issues: a way to dispatch to a protected route without passing the access guard, a caller identity that can be forged or swapped inside a scope, personal data written to logs or metrics, and a generator output that bypasses validation.

The access guard fails closed by design: a missing caller, caller kind, policy evaluator or route must deny or fail. A case where it allows instead is a vulnerability.
