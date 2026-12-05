# Dapr

The Dapr adapter publishes and subscribes through a Dapr pub/sub component, which gives Sinew access to every broker Dapr supports and lets services in other languages join through their own Dapr sidecars. Use it for brokers without a native adapter (NATS, Kinesis, EventBridge and others), or when your platform already runs Dapr and you want the framework's outbox, dedupe and ordering on top of it.

## Quick start

```bash
dotnet add package Sinew.Transport.Dapr
```

```yaml
# components/pubsub.yaml
apiVersion: dapr.io/v1alpha1
kind: Component
metadata:
  name: shop-pubsub
spec:
  type: pubsub.redis
  version: v1
  metadata:
    - name: redisHost
      value: localhost:6379
```

```json
{
  "Sinew": {
    "ServiceName": "loyalty",
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Loyalty" },
    "Transports": {
      "polyglot": { "Provider": "Dapr", "Component": "shop-pubsub" }
    },
    "Routes": { "loyalty.*": "polyglot", "orders.order-confirmed": "polyglot" }
  }
}
```

```csharp
o.AddTransport("polyglot", t => t.UseDapr("shop-pubsub"));
```

A Node.js marketing service subscribed to `orders` through its own sidecar receives `OrderConfirmed` as a CloudEvent it can read without any .NET library.

## When to use it

| Good fit | Poor fit |
|---|---|
| A broker with no native Sinew adapter | Routes that need native ordering, delay or dedupe |
| Polyglot services sharing events | Lowest latency (every message crosses the sidecar) |
| Platforms that already standardise on Dapr | Hyperscale tiers that rely on offset checkpoints |

## How it works

- **Publishing.** The relay reads committed outbox rows and calls the sidecar's publish API with the envelope as a CloudEvent. The resolved topic goes in the CloudEvents `subject`.
- **Subscribing.** The adapter registers programmatic subscriptions with the sidecar. The sidecar delivers each message to the app; the consumer host runs the handler and dedupe record in one transaction, then answers the sidecar with success, retry or drop.
- **One outbox owner.** Dapr has its own outbox feature. Do not enable it for the same flow: Sinew's outbox commits with your business data and is the single owner of staging, dedupe, retries and settlement.

## Capabilities

The adapter cannot know what the underlying component guarantees, so it reports conservative capabilities:

| Capability | Reported | Consequence |
|---|---|---|
| Ordering | None | Ordered routes need `.Sharded(n)`, each shard a separate Dapr topic with one consuming instance; otherwise startup refuses |
| Native dedupe | No | Inbox dedupe |
| Native delay | No | Store schedules |
| Native dead letter | No | Quarantine |
| Lease renewal | No | Keep handlers within the component's delivery timeout |
| Max message | Component-dependent; adapter default 256 KiB | Claim check above it |
| Broker-side filtering | Dapr routing rules | Used for `[Subscribe]` patterns where the rule can express them, otherwise filtered in the consumer |

Set `Capabilities` overrides only when the component and broker really provide the guarantee, and run the conformance kit against that component before you rely on it.

## Authentication

The app talks only to its sidecar on localhost. Broker credentials live in the Dapr component, sourced from a Dapr secret store (Key Vault, Secrets Manager, Secret Manager, Kubernetes secrets). Restrict which apps may publish and subscribe to each topic with Dapr's scoping and topic-access settings. If a Dapr API token is configured, the adapter sends it from the `DAPR_API_TOKEN` environment variable.

## Options

| Key | Default | Meaning |
|---|---|---|
| `Component` | Required | Dapr pub/sub component name |
| `SidecarEndpoint` | Dapr environment variables | Override the sidecar's gRPC endpoint |
| `Capabilities` | Conservative set above | Declare guarantees the component provides |
| Common keys | See [transports](/guide/transports/) | `MaxMessageBytes` (default 256 KiB). `AutoProvision` delegates to the component, if it creates topics |

## Topology mapping

| Logical element | Dapr |
|---|---|
| Integration event family `orders` | Dapr topic `orders` |
| Remote command family `loyalty` | Dapr topic `loyalty-commands`, consumed by one app ID |
| Topic template | Family topic; resolved topic in the CloudEvents `subject` |
| `[Subscribe("pricing.au.*")]` | Dapr routing rule on `event.subject` |
| Subscribing service | Dapr app ID |

Physical topology (consumer groups, queues) is created by the component. Topology export emits component and subscription manifests, not broker resources.

## Reaching other platforms

Event sources that are not primary transports, such as Google Eventarc (no ordering, 512 KB–1 MB events), can be reached through Dapr when needed. Treat them as unordered, best-effort-sized routes.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Sidecar not ready | Relay and consumers wait for the sidecar's health endpoint; outbox rows stay Ready |
| Component cannot reach the broker | Publish fails; relay backs off |
| Handler fails | Retry scheduled in the store; the adapter answers success so the component does not redeliver out of the framework's control |
| Unknown contract from a non-.NET publisher | Quarantined with `UnknownContract`; the adapter answers drop |

## Testing

Feature tests use the in-memory transport. Run the conformance kit against each Dapr component you plan to use in production, because guarantees differ by component.

## Limits

| Limit | Value |
|---|---|
| Ordering | None reported; sharding required for ordered routes |
| Latency | One extra local hop per message through the sidecar |
| Message size | Component-dependent |

## Related

- [Transports overview](/guide/transports/)
- [Workflows](/guide/workflows)
- [Partitioned sequential processing](/guide/messaging/partitioning)
- [Choosing Sinew](/introduction/choosing)
- [Hosting](/guide/hosting)
