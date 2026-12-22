---
title: "T1: The topology file, sinew topology and sinew environment check"
description: Decision on how the messaging topology of a service reaches the command line tool without the tool running the service, and what the environment check can state.
type: design
area: tooling
verified: 3405430
---

# T1: The topology file, `sinew topology` and `sinew environment check`

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: a file written by a real container and read by the real CLI, the entity names the Service Bus, Storage Queues and RabbitMQ adapters use (configuration only, no broker), a scripted `dotnet` and the files of a real build. Not verified: rights granted from a topology file on a real broker, Linux. Not built: an endpoint for the topology, role assignments, a comparison with a broker.
:::

**Status:** Proposed by the implementer on 2026-12-23, not reviewed; implemented · **Roadmap:** after 1.0, section 2 · **Scope:** `Sinew.Messaging` (`MessagingTopology`, `ITransportTopology`), the three broker transports, `Sinew.Tool` (`topology`, `environment`)

## Context

The tool reads routes from assembly attributes that the source generator writes. Destinations, contracts, subscriptions and the transport are different: they are arguments of calls inside `AddSinewMessaging`, often read from configuration, and the build does not know them. A built assembly therefore does not contain them, and the earlier claim that "the manifest lists both sets" was false.

The [security design](/design/security) asks for least privilege: the relay may send only to the destinations of the service, a consumer may receive only from its subscriptions. Someone has to list them.

## Invariants

1. The tool never runs the service's code and never calls a broker or a cloud ([M16](/adr/M16-quarantine-operator-endpoints-and-cli) has the same rule).
2. The topology has names only: no host name, connection string, credential or key.
3. The same configuration gives the same bytes.
4. Public API is added, not changed. A transport written for 1.0.0 still works.

## Decisions

### 1. The service writes the file

| Option | For | Against |
|---|---|---|
| **A. A service in the container describes the configuration, the service writes the file, the tool reads it (chosen)** | Exact: it reads the same registrations the host runs. The tool stays a reader of files. The file is reviewed like the route manifest | The application needs a few lines to write it |
| B. The tool builds the service's host | Nothing to write in the application | Runs application code and needs its configuration and secrets, which breaks invariant 1 |
| C. The generator reads `AddSinewMessaging` calls | Works on an assembly | Destination names are often variables or configuration; a list with silent gaps is worse than none for granting rights |
| D. An endpoint, as `MapSinewQuarantine` | Reads a deployed service | One more surface that shows internal names, for data that changes only with a release. Open for the owner |

`MessagingTopology` resolves the transport, which does not connect, and creates no sender or receiver. It can be resolved from a host that is built and not started.

### 2. The adapter names the entities

Only an adapter knows that the destination `orders` is the topic `shop-orders`. `ITransportTopology` is an optional interface with two methods, under rule 1 of [P1](/adr/P1-public-api-shape-rules-for-1-0): the transport SPI grows by optional interfaces. A transport without it is reported with the logical destination and the kind `destination`, so a reader sees that it is not a broker name.

A receiver also sends: RabbitMQ to the retry and dead-letter queues, and Service Bus a scheduled copy to a queue without sessions. Those rights are listed for the consumer, because a consumer with only a receive right fails at the first retry.

### 3. What is reported as sent

A contract counts as sent unless it was added with `inboundOnly: true`. Nothing else in the configuration says that a service only receives a contract. A service that leaves the flag out sees a send right it does not need: the error is towards a list that works, and the review of the file is the place to notice it.

The relay keeps its right on a destination configured with `PublishDirect`, because scheduled and recurring messages still go through the outbox.

### 4. `topology check` fails on any difference

There is no `--fail-on`. For a route, a narrower access is a smaller risk than a wider one. For a topology, a removed right also needs action: it should be taken away on the broker.

### 5. `environment check`

A noun with `check`, as `manifest check`, and not `doctor` or `check-env`, so the tool has one grammar. It states three things that can be read without guessing:

| Check | Source | Not covered |
|---|---|---|
| The SDK is 10.0.100 or later | `dotnet --version` in the current folder, so `global.json` applies | Workloads |
| Every runtime the target names is installed | `*.runtimeconfig.json` and `dotnet --list-runtimes`, with the roll-forward rules and `DOTNET_ROLL_FORWARD` | Another installation named by `DOTNET_ROOT`, or of another architecture |
| The target has one version of the Sinew packages | `*.deps.json`, against the list of released package IDs | Packages that leave nothing in the output |

A file the build did not write is reported as `skip`. A target with nothing to check, or without a Sinew package, exits 2: a green result for the wrong target would be misleading. Broker reachability, database schema and credentials are left out, because they need the service's configuration; the host checks them at start.

## Consequences

- `Sinew.Tool` contains `Sinew.Messaging`, so the JSON has one reader and writer.
- The file format has `topologyVersion` 1. The reader refuses another version.
- Senders and receivers that an application creates by hand are not in the file.
