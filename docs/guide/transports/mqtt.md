# MQTT

The MQTT adapter connects Sinew to an MQTT broker, so services can consume device telemetry and send commands to devices and edge gateways using topic paths and wildcards. Use it for IoT scenarios: in the e-commerce platform, warehouse scanners and shelf sensors publish stock counts that Inventory consumes, and edge gateways in stores forward orders when the network returns.

::: info Delivery stage
The MQTT adapter is deferred until a team needs it. The design and conformance requirements below are fixed so that it can be added without changes to feature code.
:::

## Quick start

```bash
dotnet add package Sinew.Transport.Mqtt
```

```json
{
  "ConnectionStrings": {
    "Inventory": "Host=inventory-db;Database=inventory;Username=inventory-app",
    "Mqtt": "mqtts://mqtt.shop.internal:8883"
  },
  "Sinew": {
    "ServiceName": "inventory",
    "Store": { "Provider": "PostgreSql", "ConnectionStringName": "Inventory" },
    "Transports": {
      "devices": { "Provider": "Mqtt", "ConnectionStringName": "Mqtt" }
    },
    "Routes": { "warehouse.*": "devices" }
  }
}
```

```csharp
[Message("warehouse.shelf-count", Version = 1)]
[Topic("warehouse.{Site}.{Aisle}")]
public sealed record ShelfCountReported(string Site, string Aisle, string Sku, int Count, DateTimeOffset At) : IIntegrationEvent;

[Subscribe("warehouse.syd-01.*")]
[Dedupe(DedupeStrategy.HandlerIsIdempotent)]   // upsert by (Sku, At)
public sealed class RecordShelfCount(InventoryDb db) : IEventHandler<ShelfCountReported> { /* ... */ }
```

The topic template resolves to the MQTT path `warehouse/syd-01/aisle-14`. The `[Subscribe]` pattern becomes the MQTT subscription `warehouse/syd-01/+`.

## When to use it

| Good fit | Poor fit |
|---|---|
| Devices and gateways that speak MQTT | Service-to-service commands (use a queue broker) |
| Topic per device, site or tenant | Per-key order across competing consumers without sharding |
| Edge store-and-forward | Large payloads |

For millions of device connections, put an IoT broker in front (Azure IoT Hub, AWS IoT Core, EMQX) and consume from it, or from Event Hubs or Kafka downstream of it.

## How it works

Devices are not Sinew services. They publish to MQTT topics directly, usually with the CloudEvents MQTT binding or raw JSON. The adapter's receiver:

1. Subscribes to the paths derived from `[Subscribe]` patterns.
2. Sets the caller kind to `Device`, with the device identity verified by the IoT broker, and checks the route's `[Access]` against it.
3. Maps raw JSON from non-.NET producers to the declared message type through the manifest allowlist. Unknown topics or payloads are quarantined with reason `UnknownContract`.
4. Runs the handler and dedupe record in one transaction, then acknowledges.

Services that publish to devices go through the outbox and relay like any other transport.

## Authentication

| Environment | Approach |
|---|---|
| Services | mTLS client certificate, or username and password from the secret store |
| Devices | Identity issued and verified by the IoT broker; the adapter trusts only the broker's verified identity, never a device ID in the payload |
| Local | Anonymous container broker |

## Options

| Key | Default | Meaning |
|---|---|---|
| `ConnectionStringName` | Required | Broker URI |
| `ClientIdPrefix` | Service name | Prefix for MQTT client IDs; the instance ID is appended |
| `QualityOfService` | `AtLeastOnce` | QoS for durable routes; best-effort routes use `AtMostOnce` |
| `SharedSubscriptions` | `true` | Use MQTT 5 shared subscriptions so instances compete for messages |
| `CleanStart` | `false` | Keep the session across reconnects so messages queued at the broker are not lost |
| Common keys | See [transports](/guide/transports/) | `MaxMessageBytes` (default 256 KiB), `AutoProvision` (no effect; MQTT topics need no provisioning) |

## Topology mapping

| Logical element | MQTT |
|---|---|
| Topic template `warehouse.{Site}.{Aisle}` | Path `warehouse/syd-01/aisle-14` |
| `*` in a `[Subscribe]` pattern | `+` (one level) |
| `#` | `#` (all remaining levels) |
| Subscribing service | Shared subscription group named after the service |
| Remote command to one device | Path `devices/{DeviceId}/commands` |
| Tenant | First path level, when tenancy is on: `seller-42/warehouse/syd-01/aisle-14` |

MQTT is the one transport where a topic level per tenant is normal, because MQTT topics are not provisioned resources and their count does not cost anything at the broker.

## Capabilities and how gaps are filled

| Concern | MQTT | Framework |
|---|---|---|
| Settlement | Protocol acknowledgement at QoS 1 | Acknowledged after the handler's transaction commits |
| Dedupe | None the framework relies on | Inbox, or idempotent handler for telemetry |
| Ordering | No per-key order across shared-subscription consumers | Ordered routes use `.Sharded(n)` with one subscriber per shard, or one subscriber |
| Delayed delivery | None | Store schedules |
| Dead letters | None | Quarantine |
| Long handlers | No lease | Keep handlers short; hand longer work to a durable local queue |
| Topic filtering | `+` and `#` wildcards at the broker | Used directly |

## Edge store-and-forward

A store gateway runs an AOT ARM64 build with a SQLite store and the durable-local transport. Orders taken while the store is offline are committed locally with their outbox rows. When the connection returns, the relay forwards them over MQTT (or any other transport) with their original message IDs, so the central Orders service deduplicates any resend.

```json
"Sinew": {
  "Store": { "Provider": "Sqlite", "ConnectionStringName": "Gateway" },
  "Transports": {
    "uplink": { "Provider": "Mqtt", "ConnectionStringName": "Mqtt" }
  },
  "Routes": { "orders.*": "uplink" }
}
```

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Broker unavailable | Relay backs off; outbox rows stay Ready. With `CleanStart` off, the broker keeps QoS 1 messages for the session |
| Consumer crashes before acknowledging | Broker redelivers at QoS 1; dedupe absorbs a committed duplicate |
| Unknown topic or payload | Quarantined with `UnknownContract` |
| Device identity missing or not allowed | Quarantined, not retried; deny metric increments |

## Testing

Test handlers with the in-memory transport: `await host.DeliverAsync(new ShelfCountReported("syd-01", "aisle-14", sku, 12, now))`. Test topic mapping with `dotnet sinew explain ShelfCountReported`, which prints the resolved MQTT path and subscription filters. The conformance kit, including hostile ingress (oversized, deep, unknown type, forged tenant), runs against a container broker.

## Limits

| Limit | Value |
|---|---|
| Message size | Broker-dependent; adapter default 256 KiB, claim check above it |
| Ordering | Per subscriber only; sharding for ordered routes |
| Native delay, dedupe, dead letter | None |

## Related

- [Transports overview](/guide/transports/)
- [Azure Event Hubs](/guide/transports/azure-event-hubs)
- [In-memory and durable-local](/guide/transports/in-memory)
- [Hosting](/guide/hosting)
- [Access policy](/guide/security/access)
