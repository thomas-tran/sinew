---
title: Azure Container Apps
description: Run the Sinew relay and receivers in Azure Container Apps with health probes, a shutdown that fits the grace period, and a safe scale rule.
type: guide
area: operations
verified: develop 931c6cd
---

# Azure Container Apps

::: info Status
Built. New in `1.1.0-rc.1`. Tested on .NET 10 and .NET 11 in in-process hosts. **Never run in Azure Container Apps.** Not built: scale rules or Bicep generated from the topology. Decision record: [ADR M22](/adr/M22-azure-hosting-packages).
:::

`Sinew.Hosting.AzureContainerApps` fits the messaging host to how Container Apps starts, names and stops a replica. It calls no Azure service.

## Prerequisites

- A service that runs messaging in a web host, even if it serves nothing but its probes.
- The `aspnet` base image. The package needs the ASP.NET Core shared framework.

## Steps

### 1. Register the host and map the probes

<<< @/../tests/Sinew.Hosting.AzureContainerApps.Tests/DocSamples/ContainerAppSamples.cs#container-app{csharp}

`UseAzureContainerApps` replaces `UseHost`. It does three things:

1. It splits the grace period. Messages in flight get the period less 5 seconds, then they are cancelled and the broker delivers them again. The host gets the period less 2 seconds.
2. It names the relay after the replica, with a random suffix, so log entries and leases can be traced to one replica.
3. It registers the message store as the readiness check.

### 2. Configure the probes

| Probe | Path | Answers 200 when |
|---|---|---|
| Startup, liveness | `/health/live` | The process serves requests |
| Readiness | `/health/ready` | The message store accepts a transaction, and your own checks tagged `ready` pass |

Liveness leaves the store out on purpose. A restart does not repair a database, and restarting every replica during an outage makes it longer.

The probes allow anonymous callers and answer with one word. Give them a port that is not the ingress target port, as in the sample. Otherwise anyone who can call the application can make it open a store transaction.

### 3. Set the grace period

The default is 30 seconds. If a handler needs longer, raise `terminationGracePeriodSeconds` in the template and `TerminationGracePeriod` here to the same value. The application cannot read the template. The minimum is 10 seconds.

### 4. Choose the replicas

Container Apps scales an app without a scale rule on HTTP traffic, down to zero ([scale rules](https://learn.microsoft.com/azure/container-apps/scale-app)). A replica that is not running relays nothing.

| The service | Minimum replicas | Scale rule |
|---|---|---|
| Runs the relay, schedules, sagas with timeouts or retention | 1 or more | Your choice |
| Only receives (`RunRelay` and `RunMaintenance` off) | 0 is possible | A rule on the queue or subscription it reads, such as `azure-servicebus` or `azure-queue`, with a managed identity |

A consumer that stages messages in its handlers writes to the outbox. It needs a relay somewhere that is always running.

## Expected result

A stop finishes inside the grace period. During a database outage the replicas leave the ingress and are not restarted. They come back when the database does.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `MapSinewProbes needs the readiness check ...` at start | `UseAzureContainerApps` was not called | Call it in `AddSinewMessaging` |
| The probes get 404 | The probe uses another port than `MapSinewProbes(port)` | Use the same port, and add it to `ASPNETCORE_HTTP_PORTS` |
| Messages are delivered twice after a deployment | Handlers ran longer than the drain time | Raise the grace period in both places |
| Messages stay in the outbox at night | The app scaled to zero | Set the minimum to 1 |

The relay's own health check is not part of readiness. One blocked shard would take every replica out of the ingress. Use `OutboxRelayHealthCheck` and the [metrics](/reference/metrics) for alerts.

## Related

- [Azure](/guide/cloud/azure)
- [Azure Monitor](/guide/cloud/azure-monitor)
- [Consumer host](/guide/messaging/consumer-host)
