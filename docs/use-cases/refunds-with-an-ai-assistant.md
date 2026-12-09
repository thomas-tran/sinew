---
title: "Use case: Refunds with an AI assistant"
description: Let an AI support assistant read a refund case while only an approved staff member can approve the refund, on every way in, and make a change to who may approve fail in CI.
type: guide
area: security
verified: develop 1e72594
---

# Use case: Refunds with an AI assistant

::: info Status
Built. Tested on .NET 10 and .NET 11: the access rules, handlers and policy in `samples/DocSamples/Refunds.cs` and the five tests in `tests/DocSamples.Tests/RefundsTests.cs`. The manifest check on this page was run against the `DocSamples` assembly for `net10.0`: the unchanged build passed, and a build with `CallerKinds.Agent` added to `ApproveRefund` exited with code 1. Not built: an MCP server or tool registration, `Sinew.AI`, an entry adapter that sets the `Agent` caller kind, and the payment of the refund. Not verified: any real agent runtime, identity provider or payment provider. Decision record: [caller identity and access design](/design/caller-identity-and-access).
:::

## Understand the use case

A customer says their parcel never arrived and asks for a refund. An AI support assistant collects the order, the tracking status and the payment into one refund case, so that a person can decide quickly. The business rule is that only an approved staff member may approve the refund.

![Who can approve a refund: staff and the other callers (the AI assistant, a marketplace partner and a nightly job) send the same refund request; a request that is not from a person is refused, a person who is not an approver is refused, and only an approver's request ends in an approved refund that records who approved.](/diagrams/uc-refund-approval-overview.svg)

<DiagramInteractive name="uc-refund-approval-overview" />

**Reading the diagram.** Each row is one step, read from top to bottom. Solid arrows are the path a request takes. Dashed red arrows are refusals.

1. **One shared path.** The staff support screen and every other caller (the AI assistant, the marketplace partner integration and the nightly returns job) send the same refund request.
2. **Is it a person?** Only people may approve, so the assistant, the integration and the job are refused.
3. **Is it an approver?** A support agent who is not on the approver list is refused.
4. **Refund approved.** Only an approver gets here, and the approval records who made it.

Rows 2 and 3 are the caller kind check and the `Refunds.Approve` policy. The [second diagram](#how-the-check-runs-in-the-pipeline) shows where they run in the dispatch pipeline.

The rule is easy to keep while there is one way in. A growing service adds more:

| Way in | Caller kind | May approve? |
|---|---|---|
| Staff support screen | `User` | Only staff that the `Refunds.Approve` policy accepts |
| AI support assistant | `Agent` | No |
| Marketplace partner integration | `Service` | No |
| Nightly returns job | `System` | No |

When the check sits in the first endpoint, each new way in has to copy it. A way in that leaves it out still compiles and passes its tests. Sinew puts the rule on the message instead. Every way in goes through the same generated pipeline, and the access check runs before the handler. A [caller kind](/guide/security/access#caller-kind) says what kind of identity made the call, so the assistant is told apart from a person before any policy runs.

### How the check runs in the pipeline

![Refund approval workflow: a staff member and the other callers (the AI assistant, the marketplace integration and the nightly job) all send ApproveRefund into the same generated pipeline; the caller kind check refuses every caller that is not a User, the Refunds.Approve policy refuses a user who is not an approver, and only an approver reaches the handler, which records the approval.](/diagrams/uc-refund-approval-workflow.svg)

<DiagramInteractive name="uc-refund-approval-workflow" />

**Reading the diagram.** Lanes are the ways in (the staff screen at the top, the other callers below the pipeline), the Sinew dispatch pipeline in the middle, and the refusals at the bottom. Solid arrows are the path of a call. Dashed red arrows are refusals. Read it from left to right:

1. A request to approve a refund arrives as `ApproveRefund`. The staff screen sends it as a `User` caller. The assistant sends it as `Agent`, the marketplace integration as `Service` and the nightly job as `System`.
2. Every request enters the same generated pipeline. No way in has its own copy of the rule.
3. The caller kind check reads `Callers = CallerKinds.User` from `[Access]`. Any other kind is refused.
4. The policy check runs `Refunds.Approve`. A user who is not on the approver list is refused.
5. Only then does `ApproveRefundHandler` run and record who approved.

The point to take away: the rule is checked once, in one place, before the handler, whichever way the request came in.

| Refusal | Detected by | What the caller gets | Handler runs? |
|---|---|---|---|
| The caller is not a `User` (assistant, marketplace, nightly job) | Caller kind check | `Denied`, code `caller-kind-not-allowed` | No |
| The user is not on the approver list | `Refunds.Approve` policy | `Denied`, code `policy-denied` | No |

## What you will build

| Piece | Role |
|---|---|
| `GetRefundCase` | Query that the assistant and staff may run |
| `ApproveRefund` | Command that only an approved person may run |
| `RefundPolicies` | Decides the `Refunds.Read` and `Refunds.Approve` policies |
| `RefundsTests` | Runs each caller kind against the command |
| Manifest baseline | Makes a change to who may approve fail in CI |

## Prerequisites

- .NET 10 SDK.
- The [access policy](/guide/security/access) page, or comfort with `[Access]`, caller kinds and policies.

## Build it

1. Write the case data. A real service reads Orders, Shipping and Payments. The sample keeps the cases in memory.

   <<< @/../samples/DocSamples/Refunds.cs#refund-data{csharp}

2. Write the two messages with their access rules. The query lists `User` and `Agent`. The command lists only `User`, so every other caller kind is refused before the handler runs.

   <<< @/../samples/DocSamples/Refunds.cs#refund-messages{csharp}

3. Write the handlers. `ApproveRefundHandler` records who approved. It does not check the caller itself, because the access check has already run.

   <<< @/../samples/DocSamples/Refunds.cs#refund-handlers{csharp}

4. Decide the policies. `Refunds.Approve` allows only the listed staff. A real service would read a role claim from its identity provider.

   <<< @/../samples/DocSamples/Refunds.cs#refund-policy{csharp}

5. Register them in a test host with one open case.

   <<< @/../tests/DocSamples.Tests/RefundsTests.cs#test-host{csharp}

6. Write the baseline manifest and commit it. From the repository root:

   ```powershell
   dotnet build samples/DocSamples -c Release -f net10.0
   dotnet run --project src/Sinew.Tool -c Release -- manifest samples/DocSamples/bin/Release/net10.0/DocSamples.dll --out sinew-routes.json
   ```

   Expected result: a line that starts `Wrote` and gives the number of routes. `ApproveRefund` lists `User` as its only caller:

   ```json
   "id": "DocSamples.Refunds.ApproveRefund",
   "kind": "command",
   "access": {
     "level": "protected",
     "policy": "Refunds.Approve",
     "callers": [
       "User"
     ]
   },
   ```

7. Add the gate to CI: run `sinew manifest check` against the built assembly with the committed baseline and `--fail-on widening`. The full CI setup, including CODEOWNERS on the file, is in [manifest and CI gate](/guide/security/manifest).

## Design decisions and alternatives

| Decision | Chosen | Alternative | Why |
|---|---|---|---|
| Where the approval rule lives | `[Access]` on `ApproveRefund` | `[Authorize]` on each endpoint, consumer and tool | Every way in runs the same check, and a new way in cannot leave it out. |
| Telling the assistant apart | Its own caller kind, `Agent` | A user identity with fewer roles | The kind is checked before any policy, and the manifest shows which routes list it. |
| Which staff may approve | A policy evaluator | A check inside the handler | The policy is named on the message and appears in the manifest. |
| An assistant acting for a manager | Still an `Agent` caller, so it is refused | Taking on the manager's rights | Sinew does not model delegation. Approval stays with a person. |
| Reviewing a change to the rule | A manifest baseline and `--fail-on widening` in CI | Reading the diff | The change becomes one named line in the check output. |

## See it in action

Run the tests:

```powershell
dotnet test tests/DocSamples.Tests -f net10.0 -- --filter-class "DocSamples.Tests.RefundsTests"
```

Expected result: 5 tests pass. These two show the rule. The first sends `ApproveRefund` as the assistant, the marketplace integration and the nightly job:

<<< @/../tests/DocSamples.Tests/RefundsTests.cs#test-other-callers{csharp}

The second sends it as a support agent who is not on the approver list, then as a manager who is:

<<< @/../tests/DocSamples.Tests/RefundsTests.cs#test-staff{csharp}

| Caller | Result | Problem code |
|---|---|---|
| Assistant (`Agent`) reads the case | The case | None |
| Assistant, marketplace (`Service`) or nightly job (`System`) approves | `Denied` | `caller-kind-not-allowed` |
| Support agent not on the approver list approves | `Denied` | `policy-denied` |
| Manager on the approver list approves | `RefundDecision` with `ApprovedBy` set to `manager-1` | None |
| Manager approves the same refund again | `Conflict` | `refund-already-approved` |

Then see the CI gate fail. In a disposable checkout, change the `Callers` property of the `ApproveRefund` attribute from `CallerKinds.User` to `CallerKinds.User | CallerKinds.Agent`. Rebuild, and run the check against the baseline from step 6:

```powershell
dotnet build samples/DocSamples -c Release -f net10.0
dotnet run --project src/Sinew.Tool -c Release -- manifest check samples/DocSamples/bin/Release/net10.0/DocSamples.dll --baseline sinew-routes.json --fail-on widening
```

Expected result, with exit code `1`. The first line, not shown, gives the route counts:

```text
WIDENING (1) - more callers or weaker checks, needs a security review
  DocSamples.Refunds.ApproveRefund
    A2 callers: [User] -> [Agent, User], added Agent

Violations: 1. If the change is intended, have it reviewed, then update the baseline:
```

The project still compiles. The check names the route and what changed, so the change shows up in review. Discard the change afterwards. The check on the unchanged assembly exits `0` with `The manifest matches the baseline`, followed by the route count.

## Limits and what is not built

- The sample shows the access rules only. Paying the refund is not built. To send a payment request that survives a restart, stage it in the outbox in the approval's transaction, as in [reliable order placement](/use-cases/reliable-order-placement).
- Sinew does not ship an MCP server, tool registration or `Sinew.AI`. Your own code builds the `Agent` caller from its authentication and sets it for the scope. See [AI agents and MCP tools](/guide/ai).
- Sinew does not model delegation. An assistant acting for a manager is still an `Agent` caller. Decide in your own code whose identity a call carries.
- The policy in the sample is a fixed list of user IDs. A real service reads roles from its identity provider.
- `RefundDesk` is in memory and loses everything on restart.
- The manifest check fails a build only where you run it. Sinew does not enforce the manifest at startup.

## Next steps

- [Access policy](/guide/security/access) for resource authorization, such as "this staff member works in this store".
- [Manifest and CI gate](/guide/security/manifest) for the CI setup.
- [E-commerce part 2](/use-cases/ecommerce/part-2-order-access) for the same gate on an HTTP API in the Aspire shop.
- [Reliable order placement](/use-cases/reliable-order-placement) for sending the payment request after approval.
