# Security policy

## Reporting a vulnerability

Please do not open a public issue for a security problem. Use GitHub's private vulnerability reporting for this repository (Security tab, "Report a vulnerability"). Include the affected version or commit, what an attacker can do, and steps to reproduce.

You will get an acknowledgement, and a fix or a mitigation plan, as quickly as the maintainers can manage; no response time is guaranteed while the project is in its early stages.

## Supported versions

Sinew has no stable release yet. Only the latest commit on `main` receives fixes.

## What counts

Examples of in-scope issues: a way to dispatch to a protected route without passing the access guard, a caller identity that can be forged or swapped inside a scope, personal data written to logs or metrics, and a generator output that bypasses validation.

The access guard fails closed by design: a missing caller, caller kind, policy evaluator or route must deny or fail. A case where it allows instead is a vulnerability.
