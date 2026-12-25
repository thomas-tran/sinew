---
title: "M22: Azure Monitor and Container Apps packages"
description: Decision on what the two Azure hosting packages do, what they leave to the platform, and which defaults of the exporter they change.
type: design
area: operations
verified: develop 931c6cd
---

# M22: Azure Monitor and Container Apps packages

::: info Status
Built. Tested on .NET 10 and .NET 11 in in-process hosts and against a local stand-in for the ingestion endpoint. Not verified: Azure Container Apps, a real Application Insights resource, Entra ID sign-in.
:::

**Status:** Proposed by the implementer on 2026-12-25 and implemented; not reviewed by the product owner · **Roadmap:** section 3, hosting packages · **Scope:** `src/Hosting/Sinew.Hosting.AzureMonitor`, `src/Hosting/Sinew.Hosting.AzureContainerApps`

## Context

Both are thin. A service can do the same with its own code, so a package is worth its cost only where the obvious code is wrong. That is the test each decision below had to pass.

## Decisions

### 1. Two packages

The exporter brings the OpenTelemetry SDK. A service in Container Apps that exports elsewhere should not get it.

### 2. Container Apps: the drain time follows from the grace period

The platform kills the process at the end of the grace period. The host timeout is that period less 2 seconds, and the drain is 3 seconds shorter again, so the host can still flush telemetry. The application cannot read the period from the platform, so a changed value has to be given twice.

### 3. Container Apps: the relay instance is the replica name and a random suffix

Two containers of one replica have the same replica name. Two relays with one name would both take themselves for the holder of a lease.

### 4. Container Apps: liveness checks nothing, readiness checks the store

| Option | Verdict |
|---|---|
| The store in liveness | Rejected. A database outage would restart every replica again and again |
| The relay in readiness | Rejected. One blocked shard would take every replica out of the ingress |
| **The store in readiness only** | Chosen |

The probes are anonymous because a probe cannot sign in. The optional port is compared with the port the connection arrived on, not with the `Host` header, which the client chooses.

### 5. Container Apps: scale rules are documentation

The rule is in the template of the app, which the service does not own. [ADR T1](/adr/T1-topology-and-environment-check) recommends against generated infrastructure for the same reason.

### 6. Azure Monitor: Microsoft's exporter, and one default changed

`Azure.Monitor.OpenTelemetry.Exporter` is a first-party package under the MIT licence. The distribution (`Azure.Monitor.OpenTelemetry.AspNetCore`) was rejected because it adds ASP.NET Core instrumentation a worker does not need.

`EnableTraceBasedLogsSampler` is off. With the default of version 1.10.0, the export test lost the log of a dispatch whose trace was sampled and exported. The activity had the flags `Recorded, RandomTraceId`, and the log arrived once the option was off. That the second flag is the cause is an inference from the test, not a statement from the exporter's source. Losing logs without a sign is worse than exporting more of them.

### 7. Azure Monitor: no connection string stops the host

The exporter would otherwise fail later or export nothing.

## Consequences

- Public API: `AddSinewAzureMonitor`, `UseAzureContainerApps`, `AzureContainerAppsOptions`, `MapSinewProbes` and the constants on `Probes`.
- `AddSinewAzureMonitor` exposes `AzureMonitorExporterOptions`, so a breaking change in the exporter's options breaks callers.
- Neither package claims Native AOT.

## Related

- [Azure Container Apps guide](/guide/cloud/azure-container-apps)
- [Azure Monitor guide](/guide/cloud/azure-monitor)
