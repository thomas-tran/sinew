---
title: Manifest and CI gate
description: Write the route manifest, commit it and fail CI when access to a route widens.
type: guide
area: security
verified: develop af13b92
---

# Manifest and CI gate

The route manifest is a JSON document that lists every route a service registers: its kind, access level, caller kinds, policy, whether it has validation and a resource authorizer, and the ordered pipeline stages. The source generator records it in the assembly at build time. `sinew manifest` writes it, and `sinew manifest check` compares it with a committed baseline, so a change to "who can call what" shows up as a diff in a pull request.

::: info Status
Built and tested on net10.0 and net11.0: the route subset: routes, access, validation, resource authorizer and pipeline stages. HTTP, MCP and transport bindings, message contracts with schemas, topics, system elevations, startup enforcement (`Manifest:Enforce`) and the analyzer diagnostics that read the file are **not built**; the [manifest design page](/design/manifest) describes them as the target.
:::

## Quick start

1. Install the tool and write the manifest next to the service:

   ```bash
   dotnet tool install --global Sinew.Tool
   sinew manifest src/Orders.Api --out src/Orders.Api/sinew-manifest.json
   git add src/Orders.Api/sinew-manifest.json
   ```

2. Make security reviewers own the file in `.github/CODEOWNERS`:

   ```text
   **/sinew-manifest.json  @shop/security-reviewers
   ```

3. Add the gate to CI (see [below](#ci-gate)). It fails when the routes built from the pull request differ from the committed file.

## How it works

- The generator emits one `[assembly: SinewRoute(...)]` attribute per route, sorted by route ID, so the manifest travels inside the compiled assembly.
- `sinew manifest` reads those attributes with `System.Reflection.Metadata`. It never loads or runs your assembly, so it works on a host that needs a database or secrets to start, and the same file comes out on every machine.
- A target is a built `.dll`, a `.csproj` (built first with `dotnet build`) or a folder with one project. Several targets are merged; a route ID that appears twice with different content is an error.
- At runtime the same data is available as `IRouteManifest` from the container (`Routes`, `ToJson()`); a test asserts that the runtime view and the attributes agree.
- The JSON is canonical: two-space indent, `\n` line endings, routes sorted by ID, caller kinds in enum order. A regenerated file is byte-identical when nothing changed, so a merge conflict is resolved by regenerating.

## What the manifest contains

```json
{
  "$schema": "urn:sinew:manifest:1",
  "manifestVersion": 1,
  "routes": [
    {
      "id": "Shop.Orders.GetOrderStatus",
      "kind": "query",
      "access": { "level": "protected", "policy": "Orders.ReadOwn", "callers": ["Agent", "User"] },
      "validation": false,
      "resourceAuthorizer": true,
      "pipeline": ["Telemetry", "Admission", "Access", "ResourceAuthorization", "Handler:Shop.Orders.GetOrderStatusHandler"]
    }
  ]
}
```

`pipeline` lists the stages the generator emitted for the route, in order. Behaviors appear as `Behavior:<type>`; the handler is the last entry. The tool rejects a file whose `manifestVersion` it does not know.

## Commands

```bash
sinew manifest <target>... [--out <file>] [--configuration <config>] [--framework <tfm>]
sinew manifest check <target>... --baseline <file> [--fail-on <classes>] [--configuration <config>] [--framework <tfm>]
sinew explain <message full name> (<target>... | --manifest <file>)
```

| Option | Default | Meaning |
|---|---|---|
| `--out` | standard output | Where `manifest` writes the file |
| `--baseline` | required for `check` | The committed manifest |
| `--fail-on` | `widening,narrowing` | Change classes that give exit code 1: `widening`, `narrowing`, `changed`, or `any` |
| `--configuration` | `Release` | Build configuration when a project is built |
| `--framework` | none | Required when the project targets several frameworks |
| `--manifest` | none | `explain` reads a manifest file instead of an assembly |

Exit codes: `0` no violations, `1` violations, `2` the tool could not run (build failure, unreadable file, unknown target).

`sinew explain Shop.Orders.GetOrderStatus` prints the pipeline stages with a one-line description each, which is the quickest way to see why a message is rejected before the handler runs.

## Gate rules

`check` classifies every difference.

| Change | Class |
|---|---|
| Protected route added | Widening |
| Internal route becomes protected | Widening |
| A caller kind is added | Widening |
| Policy name changes or the policy is removed | Widening (a reviewer decides whether the new policy is weaker) |
| A resource authorizer is removed | Widening |
| Protected route removed, route made internal, caller kind removed, resource authorizer added | Narrowing |
| Internal route added or removed, kind change, validation added or removed, pipeline stages added or removed | Changed |

The default `--fail-on widening,narrowing` fails when access changed in either direction, because a narrowing also leaves the committed file stale. `--fail-on any` fails on every difference and is the stale-file check Sinew's own CI uses. A manifest that is byte-identical to the baseline needs no flag: exit code 0.

## CI gate

The snippet fails the build when the built routes differ from the committed manifest. With CODEOWNERS on the file and "Require review from Code Owners" in branch protection, a widening cannot merge without the security reviewers.

```yaml
name: manifest-gate
on: pull_request

permissions:
  contents: read

jobs:
  manifest:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4   # pin to a commit SHA in your repository
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: 10.0.x
      - run: dotnet tool install --global Sinew.Tool
      - name: Committed manifest is up to date
        run: >
          sinew manifest check src/Orders.Api
          --baseline src/Orders.Api/sinew-manifest.json --fail-on any
```

This repository runs the same check as the `manifest-gate` job in `.github/workflows/ci.yml`, against `samples/GettingStarted/sinew-manifest.json`, using `dotnet run --project src/Sinew.Tool`. That job has the commit-SHA pins your own workflow should use too.

To compare with the target branch instead of the working tree, write the base file with `git show origin/main:src/Orders.Api/sinew-manifest.json > base.json` and pass it as `--baseline`.

Azure Pipelines is the same two commands in `script:` steps after `UseDotNet@2`; no job-specific syntax is needed.

## Failure behaviour

- **Stale manifest:** `check` prints each difference with its rule and route, and exit code 1. Regenerate with `sinew manifest ... --out` and commit.
- **Build failure:** exit code 2 with the build output.
- **Merge conflicts:** regenerate; the output is deterministic.
- **Several hosts per repository:** run `check` once per host, each with its own file.

## Related

- [Access policy and caller identity](/guide/security/access)
- [Diagnostics CLI](/guide/diagnostics)
- [Manifest design](/design/manifest)
