---
title: "A1: Integrate with Microsoft Agent Framework durable agents; do not rebuild them"
description: Decision to integrate with Microsoft Agent Framework durable agents instead of building a durable agent runtime.
type: design
area: durability
verified: 0e051d9
---

# A1: Integrate with Microsoft Agent Framework durable agents; do not rebuild them

::: info Status
Not built. This record states a decision for the Azure stack step. No durable-agent or Durable Task package exists yet, and nothing here is verified against code.
:::

**Status:** Accepted by the product owner (2026-12-06) · **Scope:** Azure stack step, after the core is verified

## Context

Microsoft Agent Framework (MAF) released a harness (single in-process agent with planning, tool approval, compaction) and a GA durable extension. The durable extension (`Microsoft.Agents.AI.DurableTask`, `Microsoft.Agents.AI.Hosting.AzureFunctions`) runs agents as Durable Task entities and multi-step flows as orchestrations on the Durable Task Scheduler. State is saved outside the worker, a turn commits once at its end, and a retried completed request returns the cached answer. The blog states that tools still need their own idempotency, because a crash between a tool's side effect and the turn commit can repeat the side effect. Package versions, licences, MCP and A2A support were not stated in the pages read; verify each on nuget.org before use.

## Decision

1. **Do not build an agent runtime, agent state store, replay engine or chat-history store.** Microsoft's runtime already does this, and ADR-004 already says long processes belong to a workflow engine. Rebuilding it would duplicate a maintained product and compete with it.
2. **Support the combination** with three small, separately packaged pieces, all after the core and in the Azure step:
   - **Sinew as the tool layer.** Expose selected commands and queries as agent tools (`AIFunction` from `Microsoft.Extensions.AI`, and MCP where the SDK is Microsoft's or open-licensed). The tool call runs through the normal pipeline, so access policy, caller identity, validation and audit apply to what an agent does, with the agent as a distinct caller kind. This is the gap the blog leaves to the developer.
   - **Sinew idempotency for tools.** The inbox and idempotency key from stage 3 give a tool a stored result per call ID, which closes the duplicate-side-effect window the blog describes. The outbox makes a tool's database write and its outgoing message one transaction.
   - **A Durable Task bridge** (`Sinew.Workflows.DurableTask`, already in the package layout): a handler can start, signal or query an orchestration or agent entity, and an orchestration can dispatch Sinew commands as activities. Long-running human-in-the-loop flows stay in Durable Task.
3. **Lightweight applications are unaffected.** None of this is in `Sinew` or `Sinew.Abstractions`. An application without agents takes no dependency on `Microsoft.Agents.*` or `Microsoft.DurableTask`.

## Why this is worth doing

- Agents call the system's commands. Without a policy layer in front of those calls, an agent has whatever rights its service account has. Sinew's fail-closed access guard and manifest are the control a CTO needs to see.
- Sagas and long-running flows are already in scope (ADR-004). Agents are one more caller of the same flows, so the cost is an adapter, not a new subsystem.

## Why not more

- Durable agent state, schema migration, retention and the scheduler dashboard are large and change quickly. Matching them is not a differentiator.
- The harness and the durable extension are not described together in the pages read, so a combined API may still change.

## Limits and open questions

- Nothing here is built. No claim in the docs may say otherwise until it is.
- Confirm licences, versions and AOT status of `Microsoft.Agents.*`, `Microsoft.DurableTask.*` and the MCP SDK before adding any reference (engineering-standards.md, Dependencies and licences).
- Durable Task Scheduler is an Azure service; testing it needs the emulator or a subscription. The other clouds would need their own workflow engine (Temporal) behind the same bridge interface.
