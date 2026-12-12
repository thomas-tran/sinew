---
title: Manifest and CI gate
description: Write the route manifest, commit it and fail CI when access to a route widens.
type: guide
area: security
verified: develop 01245cb
---

# Manifest and CI gate

The route manifest is a JSON file that lists every route a service registers, with who may call it and which checks run first. You commit it next to the service. In CI, `sinew manifest check` builds the routes from the pull request and compares them with the committed file. When access changed, CI fails until the author regenerates the file, and the regenerated file shows up in the pull request where your security reviewers own it. That is how a change to "who can call what" cannot merge unseen.

::: info Status
Built. Tested on .NET 10 and .NET 11 for the route subset: route ID, kind, access level, caller kinds, policy name, validation and resource-authorizer flags, and pipeline stages. Not built: HTTP, MCP and transport bindings, message contracts with schemas, topics, system elevations, startup enforcement (`Manifest:Enforce`) and the analyzer diagnostics that read the file. The [manifest design page](/design/manifest) describes them as the target.
:::

## Prerequisites

- A service whose handlers are compiled with the Sinew source generator (a reference to the `Sinew` package).
- A repository on a platform with code owners and required reviews, such as GitHub branch protection or Azure Repos branch policies. Without required review the gate only makes the change visible; it does not stop it.

## What the gate protects

**Widening** is any change that lets more callers reach a route, or removes a check that ran before the handler. These are the cases a security reviewer must see:

- A route becomes callable from outside the process. In Sinew that means the message gains `[Access]`: a route without it is internal, and `MapCommand` and `MapQuery` refuse to map an internal route to HTTP. So "internal to protected" is a widening even though the runtime check becomes stricter: the route is now eligible to be exposed.
- A caller kind is added to `Callers`, for example `Agent`.
- The policy is removed, or replaced by another one.
- The route's `IResourceAuthorizer<TMessage>` is deleted.

The gate makes every such change edit one file. Code owners on that file turn "the file changed" into "a security reviewer approved it".

## Quick start

1. Install the tool and write the manifest next to the service. Give the host project; the routes of the module projects it references are read too (see [Several projects and modules](#several-projects-and-modules)):

   ```bash
   dotnet tool install --global Sinew.Tool --version 1.0.0-rc.2
   sinew manifest src/Orders.Api --out src/Orders.Api/sinew-manifest.json
   git add src/Orders.Api/sinew-manifest.json
   ```

2. Make security reviewers own the file, and the code that defines your authorization policies, in `.github/CODEOWNERS`:

   ```text
   **/sinew-manifest.json        @shop/security-reviewers
   src/Orders.Api/Authorization/ @shop/security-reviewers
   ```

   The manifest records a policy's name, not what the policy requires. Owning the policy code closes that gap (see [What the gate does not see](#what-the-gate-does-not-see)).

3. Turn on "Require review from Code Owners" in branch protection for the target branch.

4. Add the gate to CI (see [CI gate](#ci-gate)).

**Expected result:** a pull request that adds `Agent` to the callers of `GetOrderStatus` without regenerating the file fails CI with this report, and exit code 1:

```text
Routes read from Orders.Api (1), Orders.Module (2).
Manifest check: 3 routes in the baseline, 3 now.

WIDENING (1) - more callers or weaker checks, needs a security review
  Shop.Orders.GetOrderStatus
    A2 callers: [User] -> [Agent, User], added Agent

Violations: 1. If the change is intended, have it reviewed, then update the baseline:
  sinew manifest src/Orders.Api --out src/Orders.Api/sinew-manifest.json
```

The author runs the printed command and commits the file. CI passes, and the pull request now changes `sinew-manifest.json`, which requests the security reviewers.

## How it works

1. **Build.** The source generator writes one `[assembly: SinewRoute(...)]` attribute per route of that project into its assembly, sorted by route ID. The route ID is the message type's full name.
2. **Read.** `sinew manifest` reads those attributes with `System.Reflection.Metadata`. It never loads or runs an assembly, so it works for a host that needs a database or secrets to start, and every machine gets the same file. A `.csproj` or folder target is built first with `dotnet build`. From each target it follows the assembly references to the assemblies in the same output folder, so the module projects a host references are read with it. The first line on standard error names every assembly that contributed routes.
3. **Merge.** Routes from all assemblies are combined. An event handled in several projects becomes one route with all its handlers, provided every project sees the same `[Access]` on the event. A command, query or stream that appears twice is an error.
4. **Write.** The JSON is canonical: two-space indent, `\n` line endings, routes sorted by ID, caller kinds sorted by name, no timestamps or paths. Regenerating with no code change gives the same bytes, so a merge conflict in the file is resolved by regenerating it.
5. **Check.** `sinew manifest check` builds the current routes the same way, reads the baseline file, and compares them route by route. It compares content, not text: reformatting the baseline by hand is not a difference. Each difference gets a class and a rule ID (see [Gate rules](#gate-rules)), and the exit code depends on `--fail-on`.

At runtime the same data is available as `IRouteManifest` from the container (`Routes`, `ToJson()`). Sinew's own tests assert that the runtime view and the assembly attributes agree.

## Several projects and modules

Each project's generator writes only that project's routes into its own assembly. The host registers a module's routes by calling its `Add{Name}Module()`, and that call is a reference from the host assembly to the module assembly. The tool follows those references, directly and through other assemblies, to every assembly in the host's output folder, and reads the routes of each. So for a modular monolith you give only the host:

```bash
sinew manifest src/Orders.Api --out src/Orders.Api/sinew-manifest.json
```

```text
Routes read from Orders.Api (1), Inventory.Module (4), Orders.Module (2).
Wrote 7 routes to src/Orders.Api/sinew-manifest.json
```

Check the `Routes read from` line once: every project with handlers should be in it. An assembly is read once, even when it is reached from several targets, so also listing a module as a target is harmless. Two different builds with one assembly name, such as two services whose host assembly is called `Api`, or a module and a stale copy of it in another target's folder, stop the command with both paths: the manifest keys routes by assembly name and would keep only one.

What is followed and what is not:

| Case | Read? |
|---|---|
| A module project the host references and calls `Add{Name}Module()` on | Yes |
| A module referenced through another project, such as a composition project | Yes |
| A package assembly in the output folder that carries generated routes | Yes, when the host references it |
| A `.dll` left in the output folder from an earlier build that nothing references any more | No |
| A module loaded at runtime without a compile-time reference (plugin loading) | No. List its built `.dll` as another target |

A target is an error only when neither it nor anything it references has routes (`... and the assemblies it references in its folder have no Sinew routes`), so a thin host with no handlers of its own works.

For a repository with several hosts, keep one manifest per host and run `check` once per host.

## What the manifest contains

```json
{
  "$schema": "urn:sinew:manifest:1",
  "manifestVersion": 1,
  "routes": [
    {
      "id": "Shop.Orders.GetOrderStatus",
      "kind": "query",
      "access": {
        "level": "protected",
        "policy": "Orders.ReadOwn",
        "callers": [
          "Agent",
          "User"
        ]
      },
      "validation": false,
      "resourceAuthorizer": true,
      "pipeline": [
        "Telemetry",
        "Admission",
        "Access",
        "ResourceAuthorizer:Shop.Orders.OwnOrdersOnly",
        "Handler:Shop.Orders.GetOrderStatusHandler"
      ]
    }
  ]
}
```

| Field | Meaning |
|---|---|
| `id` | The message type's full name |
| `kind` | `command`, `query`, `event` or `stream` |
| `access.level` | `internal` (no `[Access]`) or `protected` |
| `access.policy` | The `[Access]` policy name. Absent when there is none |
| `access.callers` | Caller kinds allowed on a protected route, sorted by name. Always empty on an internal route, which accepts any caller kind |
| `validation` | Whether at least one `IValidator<TMessage>` exists |
| `resourceAuthorizer` | Whether at least one `IResourceAuthorizer<TMessage>` exists |
| `pipeline` | The stages in execution order |

Pipeline stages are written as `Telemetry`, `Admission` and `Access`, followed by `Validator:<type>`, `ResourceAuthorizer:<type>`, `Behavior:<type>`, `Before:<type>`, `Handler:<type>`, `After:<type>` and `Finally:<type>` as they apply. A generic behavior is named by its open type. An event route lists the gate stages and one `Handler:` entry per handler.

The tool rejects a file whose `manifestVersion` it does not know.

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
| `--fail-on` | `any` | Comma-separated change classes that give exit code 1: `widening`, `narrowing`, `changed`, or `any`. An empty list is an error (exit code 2), not a pass |
| `--configuration` | `Release` | Build configuration when a project is built |
| `--framework` | none | Required when the project targets several frameworks |
| `--manifest` | none | `explain` reads a manifest file instead of an assembly |

A target is a built `.dll`, a `.csproj`, or a folder that holds exactly one `.csproj`. Building a project runs its MSBuild targets and analyzers; pass the built `.dll` for a project you do not trust.

Exit codes: `0` no violations, `1` violations, `2` the tool could not run (build failure, unreadable file, unknown target, duplicate route).

`sinew explain Shop.Orders.GetOrderStatus src/Orders.Api` prints the pipeline stages with a one-line description each, which is the quickest way to see why a message is rejected before the handler runs.

## Gate rules

`check` puts every difference in one class.

| Change | Class | Rule |
|---|---|---|
| Protected route added | Widening | A1 |
| Internal route becomes protected | Widening | A1 |
| Caller kind added | Widening | A2 |
| Policy removed, or renamed | Widening (a reviewer decides whether the new policy is weaker) | A4 |
| Resource authorizer removed | Widening | A5 |
| Protected route removed, route made internal, caller kind removed, policy added to a route that had none, resource authorizer added | Narrowing | A10 |
| Validation added or removed, pipeline stage added, removed or reordered | Changed | A11 |
| Internal route added or removed, route kind changed | Changed | R1 |

Callers and policy are compared only on protected routes; an internal route ignores them at runtime, so the gate does too.

A renamed or moved message type changes its route ID, so it shows as one route removed and one added.

### Choosing `--fail-on`

Any difference, in any class, means the committed file no longer matches the code. The classes decide only which differences fail the build.

| Value | Use it when |
|---|---|
| `any` (default) | **Recommended for CI.** The committed file always matches the code, so every pull request's diff of the file shows only that pull request's changes |
| `widening,narrowing` | You want `Changed` differences, such as a new internal route or behavior, to pass. The file then drifts, and the next access change also shows the accumulated unrelated changes to the reviewer |
| `widening` | Not recommended: a narrowing passes and leaves the file stale |

Removing a validator or a behavior is `Changed`, not `Widening`. With the default it still fails CI and still changes the code-owned file, so a reviewer sees it.

## CI gate

The workflow fails when the routes built from the pull request differ from the committed file.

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
      - run: dotnet tool install --global Sinew.Tool --version 1.0.0-rc.2
      - name: Committed manifest is up to date
        run: >
          sinew manifest check src/Orders.Api
          --baseline src/Orders.Api/sinew-manifest.json
```

Pin the tool version, as above, so a tool upgrade cannot change the classification or the file format under you. Upgrade it in its own pull request.

This repository runs the same check as the `manifest-gate` job in `.github/workflows/ci.yml`, against `samples/GettingStarted/sinew-manifest.json`, using `dotnet run --project src/Sinew.Tool`. That job has the commit-SHA pins your own workflow should use too.

To also see the classified changes against the target branch, for example in the job log, compare with the file on that branch:

```bash
git show origin/main:src/Orders.Api/sinew-manifest.json > base.json
sinew manifest check src/Orders.Api --baseline base.json --fail-on widening
```

Azure Pipelines is the same commands in `script:` steps after `UseDotNet@2`.

## Why a pull request and not configuration

Access rules live in code (`[Access]` on the message) and reach production only through a reviewed pull request. Moving them into runtime configuration, such as app settings, environment variables or a portal, would make access faster to change but would lose what this gate gives you:

| | Code, manifest and pull request | Runtime configuration |
|---|---|---|
| Review | Required by code owners before merge | Only if the configuration is itself in the repository and code-owned |
| Audit | Git history shows who approved which change | Depends on the store; often per environment and unlogged |
| Checked before it runs | Yes, in CI | No, it is live when it is set |
| Same in every environment | Yes, one compiled definition | Environments can drift apart |
| Who can widen | Anyone who passes review | Anyone with write access to the configuration or the deployment |

Keep widening in code. Runtime switches are reasonable only for changes that narrow, such as turning a route off in an incident, because those fail safe.

## What the gate does not see

The manifest describes the access check on each route. It does not describe every way a call can arrive, or what a policy allows.

| Gap | Why | What you do |
|---|---|---|
| A policy's definition changes | The manifest records the policy name only. Editing what `Orders.ReadOwn` requires does not change the file | Code-own the code that registers the policies (Quick start step 2) |
| Modules loaded without a compile-time reference | The tool finds modules through the host's assembly references | List the module's built `.dll` as another target |
| Hand-written entry points | An internal route accepts any caller kind. Your own endpoint or job that sets a caller context and dispatches an internal message exposes it without changing the manifest | Expose routes through `MapCommand` and `MapQuery`, which require `[Access]`. Review code that calls `ICallerContextAccessor.Set` |
| HTTP, MCP and transport bindings | Not built in the manifest | Review endpoint and consumer registration in code |
| A dishonest author with merge rights | The attributes are metadata the build writes; a changed build can write anything. See the [threat model](/design/security) | The gate catches mistakes. Merge rights and required review are the control against a malicious change |

## Failure behaviour and troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| Exit code 1 and a report of changes | The committed file is stale | If the change is intended, run the printed `sinew manifest ... --out` command and commit the file |
| `error: '...' and the assemblies it references in its folder have no Sinew routes` | The target is not the host or a project with handlers, or was built without the generator | Pass the host project, or remove the target from the list |
| A module is missing from `Routes read from` | The host does not reference it at compile time, or it is not in the host's output folder | List the module's built `.dll` as another target |
| `error: Route '...' is defined twice` | Two targets, or two handlers, claim the same command, query or stream | Remove the duplicate handler, or the duplicate target |
| `error: Event '...' has different access in two modules` | Two projects were built against different versions of the event type | Rebuild them against the same contracts |
| `error: The project did not report an output assembly` | The project targets several frameworks | Add `--framework net10.0` |
| `error: The baseline file was not found` | No committed manifest yet | Run `sinew manifest ... --out <file>` and commit it |
| Exit code 2 with build output | The build failed | Fix the build |
| Merge conflict in the manifest | Two pull requests changed routes | Regenerate the file; the output is deterministic |

## Related

- [Access policy and caller identity](/guide/security/access)
- [HTTP endpoints](/guide/http)
- [Diagnostics CLI](/guide/diagnostics)
- [Security design and threat model](/design/security)
- [Manifest design](/design/manifest)
