---
title: Operations
description: Where to find the runbooks, the failure behaviour, the metrics and the observability setup for running Sinew services.
type: operations
area: operations
verified: 5457b84
---

# Operations

::: info Status
Built. Tested on .NET 10 and .NET 11. Metrics, health checks and runbooks are described from the code and tests. Not verified: production load, any real cloud service, and the dashboard views of the Aspire sample. Each linked page carries its own status.
:::

This section is for the person who runs a Sinew service. Read it when the service is about to go live and again when something is wrong.

## Signals to watch

| Page | What it gives you |
|---|---|
| [Observability](/guide/observability) | How to export traces and metrics, and which health checks exist |
| [Metrics reference](/reference/metrics) | Every instrument, its unit and tags |
| [Messaging telemetry](/guide/messaging/telemetry) | Trace propagation and the messaging instruments |
| [Diagnostics and CLI](/guide/diagnostics) | The `sinew` tool: manifest, manifest check, explain and quarantine |

## Failure and recovery

| Page | What it gives you |
|---|---|
| [Failure behaviour](/guide/operations/failure-behaviour) | What the framework does for each failure, the guarantee, and what you do |
| [Runbook: blocked outbox shard](/guide/operations/outbox-runbook) | Symptom, cause, check, fix and how to confirm |
| [Quarantine](/guide/durability/quarantine) | Listing, replaying and discarding rejected messages |
| [Consumer lifecycle](/guide/messaging/consumer-lifecycle) | Failure policies and what each does to a message |
| [Retention](/guide/messaging/retention) | How long inbox and sent outbox rows are kept, and why the inbox window matters |
| [Admission and overload](/guide/hyperscale/admission) | What the dispatcher refuses today: nesting depth and expired deadlines. Load shedding is not built |

## Before go-live

1. Choose a durable store. The in-memory store loses everything on restart ([stores](/guide/stores/)).
2. Keep encryption keys outside the process ([Key Vault key provider](/guide/security/key-vault)).
3. Set the inbox retention window longer than the longest redelivery ([retention](/guide/messaging/retention)).
4. Add the relay, store and receiver health checks ([observability](/guide/observability)).
5. Run the manifest check in CI ([manifest](/guide/security/manifest)).

## Limits

No performance numbers are given here. Recorded benchmarks, with the machine named, are in [stage status](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/stages.md#performance). Capacity planning for a real load is not verified.

## Related

- [Learning path](/introduction/learning-path)
- [Reference](/reference/)
