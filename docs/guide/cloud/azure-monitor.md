---
title: Azure Monitor
description: Send the traces, metrics and logs of a Sinew service to Application Insights with one registration.
type: guide
area: operations
verified: develop 931c6cd
---

# Azure Monitor

::: info Status
Built. New in `1.1.0-rc.1`. Tested on .NET 10 and .NET 11 against a local stand-in for the ingestion endpoint, which shows what is sent and not what Azure does with it. Not verified: a real Application Insights resource, Entra ID sign-in, live metrics. Decision record: [ADR M22](/adr/M22-azure-hosting-packages).
:::

`Sinew.Hosting.AzureMonitor` registers Microsoft's Azure Monitor exporter for OpenTelemetry and subscribes it to the traces and metrics named `Sinew`.

## Prerequisites

- An Application Insights resource and its connection string in `APPLICATIONINSIGHTS_CONNECTION_STRING`.
- For Entra ID sign-in: the role Monitoring Metrics Publisher on that resource, for the identity of the service.

## Steps

### 1. Register the export

<<< @/../tests/Sinew.Hosting.AzureMonitor.Tests/DocSamples/AzureMonitorSamples.cs#azure-monitor{csharp}

The call returns the `OpenTelemetryBuilder`. Add the instrumentation of ASP.NET Core, `HttpClient` or your database driver to it. The host does not start without a connection string.

### 2. Decide on sampling and logs

- Traces are sampled by the exporter. Set `TracesPerSecond` or `SamplingRatio` to choose the rate.
- Logs are exported whether or not their trace is sampled. Limit them with log levels.
- Metrics are not sampled.

This differs from the exporter's default, which exports the logs of sampled traces only. Version 1.10.0 also dropped the logs of sampled traces in our tests on .NET 10, so the package turns that filter off (`EnableTraceBasedLogsSampler`). You can turn it on again in `configure`.

### 3. Decide what may be stored

| Setting | Default | Reason to change it |
|---|---|---|
| `DisableOfflineStorage` | `false` | Telemetry that could not be sent waits in files on the local disk |
| `EnableLiveMetrics` | `true` | Opens another connection to Azure |
| `APPLICATIONINSIGHTS_STATSBEAT_DISABLED` (environment) | not set | The exporter sends statistics about itself to Microsoft |

## Expected result

A dispatch appears as a trace with its route, the `sinew.*` metrics appear as custom metrics, and the logs of the application appear with the trace they belong to.

## Limits

- Do not combine this with another Azure Monitor exporter or distribution in one application, or every item is sent twice. Add the source and the meter named `Sinew` to that one instead.
- Sinew puts no payload in its telemetry. Your own logs and tags are yours to check.
- A service without a resource name appears as `unknown_service`.

## Related

- [Observability](/guide/observability)
- [Metrics](/reference/metrics)
- [Messaging telemetry](/guide/messaging/telemetry)
