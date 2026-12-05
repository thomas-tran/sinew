# Manifest and CI gate

The manifest is a JSON document that lists every route in a service: who may call it, where it is bound (HTTP, transport, MCP), which message contracts it sends and receives with their schemas, and which middleware runs. The source generator produces it at build time, the host checks it at startup, and CI diffs it on every pull request. Use it to make "who can call what" a reviewable artefact instead of something you discover in an incident.

## Quick start

1. Generate the manifest and commit it next to the service:

   ```bash
   dotnet tool install --global Sinew.Tool
   dotnet sinew manifest --project src/Orders.Api -o src/Orders.Api/sinew.manifest.json
   git add src/Orders.Api/sinew.manifest.json
   ```

2. Make security reviewers own the file in `.github/CODEOWNERS`:

   ```text
   **/sinew.manifest.json  @shop/security-reviewers
   ```

3. Add the CI gate (full samples [below](#ci-samples)). It fails the build when the committed manifest is stale, when a contract breaks compatibility, or when access widens without the manifest change being part of the pull request.

From then on, exposing a route changes the manifest file, and CODEOWNERS routes that change to a security reviewer.

## How it works

- At build time the generator embeds a partial manifest in each assembly: routes, access, contracts, pipelines and topics.
- `dotnet sinew manifest` loads the host project, merges the embedded manifests of every referenced module with the host's bindings (`MapCommand`, `MapMcpTools`, transport routes from configuration) and writes one file.
- At startup the host compares its runtime bindings with the embedded manifest. With `Manifest:Enforce` (default `true`) it refuses to start if, for example, a route is bound to an endpoint the manifest does not list.
- The committed file is also an `AdditionalFiles` input to the analyzers, which is how [SNW0103](/reference/analyzers) (access widened) and SNW0104 (breaking schema change) warn in the IDE before CI does.

The [manifest design page](/design/manifest) has the complete JSON schema.

## What the manifest contains

```json
{
  "manifestVersion": 1,
  "service": "orders",
  "assemblyVersion": "1.8.0",
  "routes": [
    {
      "id": "Shop.Orders.PlaceOrder",
      "kind": "command",
      "result": "Shop.Orders.OrderReceipt",
      "access": { "level": "protected", "policy": "Orders.Place", "callers": ["User", "Service", "Workload"] },
      "bindings": [ { "type": "http", "method": "POST", "pattern": "/orders" } ],
      "transactional": true,
      "idempotent": { "window": "24:00:00" },
      "admission": { "priority": "Critical", "rateLimit": "per-user" },
      "pipeline": [
        "Telemetry", "Admission", "Access", "RateLimit", "Validation",
        "Behavior:Shop.Platform.Timing(100)", "Behavior:Shop.Orders.TenantAudit(200)",
        "UnitOfWork", "Handler:Shop.Orders.PlaceOrderHandler"
      ],
      "publishes": ["orders.order-placed"]
    },
    {
      "id": "Shop.Orders.GetOrderStatus",
      "kind": "query",
      "access": { "level": "protected", "policy": "Orders.ReadOwn", "callers": ["User", "Agent"] },
      "resourceAuthorizer": "Shop.Orders.OwnOrdersOnly",
      "bindings": [
        { "type": "http", "method": "GET", "pattern": "/orders/{orderId}/status" },
        { "type": "mcp", "tool": "get_order_status" }
      ]
    },
    {
      "id": "Shop.Orders.CheckoutSaga",
      "kind": "saga",
      "access": { "level": "workload", "callers": ["Workload"] },
      "bindings": [
        { "type": "transport", "transport": "events", "subscribes": ["inventory.stock-reserved", "inventory.stock-reservation-failed"] },
        { "type": "transport", "transport": "commands", "subscribes": ["payments.payment-authorized", "payments.payment-declined"] }
      ]
    }
  ],
  "contracts": [
    {
      "name": "orders.order-placed",
      "version": 1,
      "direction": "publish",
      "clrType": "Shop.Orders.Contracts.OrderPlaced",
      "delivery": "Durable",
      "orderingKey": "OrderId",
      "encrypted": false,
      "personalData": [],
      "transport": "events",
      "compatibility": "Full",
      "schema": {
        "type": "object",
        "required": ["orderId", "customerId", "lines", "total"],
        "properties": {
          "orderId":    { "type": "string", "format": "uuid" },
          "customerId": { "type": "string", "format": "uuid" },
          "lines":      { "type": "array", "items": { "$ref": "#/$defs/OrderLine" } },
          "total":      { "type": "number" }
        }
      }
    }
  ],
  "topics": { "templates": [], "allowed": [] },
  "systemElevations": [
    { "from": "Shop.Orders.CancelOrder", "to": "payments.void-payment" }
  ]
}
```

| Section | What a reviewer looks for |
|---|---|
| `routes[].access` | Level (`internal`, `protected`, `workload`), policy name, caller kinds |
| `routes[].bindings` | New HTTP endpoints, new MCP tools, new transport subscriptions |
| `routes[].pipeline` | A route that lost auditing, tenant checks or validation |
| `contracts[]` | Wire name, version, schema, delivery mode, encryption and personal-data fields |
| `topics` | New topic templates or runtime topic patterns (see [topics](/guide/messaging/topics-and-broadcast)) |
| `systemElevations` | Handlers that call `AsSystem` and the routes they elevate to |

Internal routes are listed with `"level": "internal"` and no bindings, so the file is a complete inventory.

## Commands

```bash
# Write the manifest for a host project (builds it first unless --no-build)
dotnet sinew manifest --project src/Orders.Api -o artifacts/manifest.json

# Compare a manifest with a baseline
dotnet sinew diff --base main/sinew.manifest.json --current artifacts/manifest.json
```

| Option | Command | Default | Meaning |
|---|---|---|---|
| `--project` | `manifest` | current directory | Host project to load |
| `-o`, `--output` | `manifest` | `sinew.manifest.json` | Output path |
| `--configuration` | `manifest` | `Release` | Build configuration |
| `--environment` | `manifest` | `Production` | Which appsettings to read transport routes from |
| `--base` | `diff` | required | Baseline manifest (usually from the target branch) |
| `--current` | `diff` | the committed manifest of `--project` | Manifest to compare |
| `--fail-on` | `diff` | `widening,breaking` | Change classes that return a non-zero exit code. `any` fails on every difference (use it for the stale-file check) |
| `--format` | `diff` | `text` | `text`, `markdown` (for a pull request comment) or `json` |

Exit codes: `0` no violations, `1` violations found, `2` the tool could not run (build failure, unreadable file).

## Gate rules

`diff` classifies every change into one of four classes.

### Access

| Change | Class |
|---|---|
| Internal route becomes protected (new `[Access]`) | Widening |
| A caller kind is added to `Callers` (for example `Agent`) | Widening |
| A new binding: HTTP endpoint, MCP tool, transport subscription | Widening |
| Policy name changes | Widening (the new policy may be weaker; a reviewer decides) |
| A resource authorizer is removed | Widening |
| A new `AsSystem` elevation or a route starts accepting `System` | Widening |
| A new topic template or allowed runtime topic pattern | Widening |
| Caller kinds removed, binding removed, route made internal | Narrowing (informational) |
| Behavior added or removed from a route's pipeline | Changed (informational, shown in the report) |

### Schema compatibility

Each contract has a compatibility mode, `Full` by default for integration events and remote commands, because producers and consumers deploy independently. `Backward` (new readers read old messages) can be set per contract when you control the deployment order.

| Change to a contract at the same version | `Full` | `Backward` |
|---|---|---|
| Add an optional property | OK | OK |
| Add a required property | Breaking | Breaking |
| Remove an optional property | Review (readers that use it silently get the default) | Review |
| Remove a required property | Breaking (old readers fail) | OK |
| Change a property type, or rename it | Breaking | Breaking |
| Add an enum value | Breaking (old readers fail) | OK |
| Change `[Message]` name or `[OrderingKey]` | Breaking | Breaking |
| Turn `[Encrypted]` off | Widening | Widening |

A breaking change is allowed only as a **new version**: add `[Message("orders.order-placed", Version = 2)]` on a new record, keep version 1 readable for at least one release, and publish both while consumers move. The gate then reports "new contract version" instead of "breaking". See [versioning and compatibility](/design/versioning-and-compatibility).

### Stale manifest

If the manifest generated from the pull request's code differs from the committed file at all, the build fails with the instruction to regenerate and commit it. This is what makes CODEOWNERS effective: any widening necessarily changes a file that security reviewers own.

## CI samples

### GitHub Actions

```yaml
name: manifest-gate
on: pull_request

jobs:
  manifest:
    runs-on: ubuntu-latest
    permissions:
      contents: read
      pull-requests: write
    steps:
      - uses: actions/checkout@v4
        with:
          fetch-depth: 0
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: |
            10.0.x
            11.0.x
      - run: dotnet tool restore

      - name: Generate manifest
        run: dotnet sinew manifest --project src/Orders.Api -o artifacts/manifest.json

      - name: Committed manifest is up to date
        run: >
          dotnet sinew diff
          --base src/Orders.Api/sinew.manifest.json
          --current artifacts/manifest.json --fail-on any

      - name: Diff against target branch
        run: |
          git show origin/${{ github.base_ref }}:src/Orders.Api/sinew.manifest.json > base-manifest.json
          dotnet sinew diff --base base-manifest.json --current artifacts/manifest.json \
            --fail-on breaking --format markdown > manifest-diff.md

      - name: Comment on pull request
        if: always()
        run: gh pr comment ${{ github.event.pull_request.number }} --body-file manifest-diff.md
        env:
          GH_TOKEN: ${{ github.token }}
```

The target-branch diff fails only on breaking schema changes. Widenings are allowed through because the stale-file check has already forced them into the committed manifest, and branch protection with "Require review from Code Owners" makes the security team approve that file.

### Azure Pipelines

```yaml
trigger: none
pr:
  branches:
    include: [ main ]

pool:
  vmImage: ubuntu-latest

steps:
  - checkout: self
    fetchDepth: 0
  - task: UseDotNet@2
    inputs:
      version: 10.0.x
  - script: dotnet tool restore
    displayName: Restore tools
  - script: dotnet sinew manifest --project src/Orders.Api -o $(Build.ArtifactStagingDirectory)/manifest.json
    displayName: Generate manifest
  - script: >
      dotnet sinew diff
      --base src/Orders.Api/sinew.manifest.json
      --current $(Build.ArtifactStagingDirectory)/manifest.json --fail-on any
    displayName: Committed manifest is up to date
  - script: |
      git show origin/$(System.PullRequest.TargetBranchName):src/Orders.Api/sinew.manifest.json > base-manifest.json
      dotnet sinew diff --base base-manifest.json \
        --current $(Build.ArtifactStagingDirectory)/manifest.json --fail-on breaking --format markdown
    displayName: Diff against target branch
```

In Azure Repos, add a branch policy with "Automatically included reviewers" for the path `/src/*/sinew.manifest.json`, required, set to the security group.

## Reviewing a diff

A typical pull request that exposes order status to the support assistant produces:

```text
Manifest diff: orders (base 1.7.0 -> current 1.8.0)

WIDENING (2) - requires CODEOWNERS approval
  Shop.Orders.GetOrderStatus
    callers: [User] -> [User, Agent]
    binding added: mcp tool "get_order_status"

CHANGED (1)
  Shop.Orders.GetOrderStatus
    pipeline: + Behavior:Shop.Platform.AgentAudit(300)

COMPATIBLE (1)
  orders.order-placed v1: optional property "channel" added

Violations: 0 breaking. Exit code 0.
```

Questions to ask for each class:

- **Widening.** Is the new caller kind needed for the use case? For `Agent`, is there a resource authorizer that limits the agent to the user it acts for? Does the policy require the right scope?
- **Changed pipeline.** Did a route lose an audit, tenant or fraud behavior? A removed behavior is the change most often missed in code review.
- **Compatible schema.** Is the new property optional on purpose, and do consumers ignore it safely?
- **New contract version.** Is version 1 still published until every consumer reads version 2?

## Failure behaviour

- **Stale manifest:** CI fails with the exact command to regenerate it.
- **Runtime drift:** the host refuses to start and names the binding that is not in the manifest. Set `Manifest:Enforce` to `false` only in local experiments.
- **Merge conflicts in the manifest:** regenerate instead of merging by hand; the generator output is deterministic and sorted.
- **Multiple hosts per repository:** run the gate once per host project, each with its own committed file.

## Testing

Run the stale-file check locally before pushing:

```bash
dotnet sinew manifest --project src/Orders.Api -o artifacts/manifest.json
dotnet sinew diff --base src/Orders.Api/sinew.manifest.json --current artifacts/manifest.json --fail-on any
```

In unit tests, `TestHost` loads the same embedded manifest, so a route that the host would refuse at startup also fails the test host.

## Related

- [Access policy and caller identity](/guide/security/access)
- [Messages, versions and schema compatibility](/guide/messages)
- [Diagnostics CLI](/guide/diagnostics)
- [Manifest design](/design/manifest)
- [Versioning and compatibility design](/design/versioning-and-compatibility)
