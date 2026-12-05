# Cells and multi-region

A cell is a full copy of a service stack (instances, database, broker) that serves a slice of customers. Cells keep a failure inside one slice; regions keep a regional outage from taking down the business. Sinew carries the cell and origin region on every message, routes requests and messages to the owning cell, and keeps deduplication working across replication. Use cells at T4, or when the blast radius of a single-region failure is no longer acceptable. Do not add them earlier: they multiply infrastructure and operations.

## Quick start

```csharp
public sealed class CustomerCellRouter(ICellMap map) : ICellRouter
{
    // Customer-owned data (carts, orders) lives in the customer's cell
    public CellId Resolve(object message, ICallerContext caller) => message switch
    {
        PlaceOrder           => map.ForCustomer(caller.UserId!),
        IOrderEvent e        => map.ForOrder(e.OrderId),
        _                    => CellId.Current,          // everything else stays local
    };
}

builder.Services.AddSinew(o => o.Cells(c =>
{
    c.Current(cell: "au-1", region: "australiaeast");
    c.Router<CustomerCellRouter>();
}));
```

```json
{
  "Sinew": {
    "Cells": { "Cell": "au-1", "Region": "australiaeast" }
  }
}
```

Each cell runs the same build with a different `Cells:Cell` value.

## How it works

- **Requests.** Usually an edge router (Front Door, CloudFront, a gateway) sends a customer to their cell, so most requests arrive in the right place. When one does not, `ICellRouter` tells the HTTP binding which cell owns it, and the binding returns `421 Misdirected Request` with the owning cell in a `X-Cell` header for the edge to retry. It does not proxy, so a misrouted request cannot become a cross-cell dependency.
- **Messages.** The envelope carries `cell` and `originregion` extensions. A message produced in cell `au-1` is consumed in `au-1` unless its route is declared shared.
- **Shared services.** Inventory is partitioned by SKU, not by customer, so it is not cellular. Orders in any cell reach it through messages on a shared route, and its replies route back by the `cell` extension.

```csharp
o.Route("inventory.*").To("events").Shared();   // consumed by the SKU-partitioned Inventory, not per cell
```

## Multi-region

Each region holds one or more cells. Databases and brokers replicate to a standby region asynchronously (for example PostgreSQL streaming replicas, Cosmos DB multi-region accounts, Kafka MirrorMaker 2, Service Bus geo-replication).

| Concern | Behaviour |
|---|---|
| Loop guard | Replicated topics carry `originregion`. A replicator never sends a message back to the region it came from |
| Per-key order | Guaranteed within a region. Each ordering key has a home region; failover moves the home and consumers resume from the replicated position |
| Order across failover | Not guaranteed for keys that had messages in flight at the moment of failover |
| Duplicates | Dedupe keys use the logical message ID, which survives replication, so a message processed in one region and replayed in another is recognised |
| Tenant residency | The tenant catalog's region pins a tenant's data and messages; failover targets for such tenants must be in an allowed region |

## Recovery point: the honest version

Cross-region replication of databases and brokers is asynchronous. Therefore:

- **Recovery point equals replication lag.** Messages and data committed in the failed region but not yet replicated are not in the standby region when you fail over.
- **Late, not lost, in most outages.** Those messages are still in the failed region's database and outbox. When it recovers, its relay delivers them. Consumers in the new home region deduplicate anything already processed.
- **Lost if the storage is destroyed.** If the failed region's storage does not come back, the unreplicated tail is gone.
- **Zero loss across regions needs synchronous replication**, which adds a cross-region round trip to every commit. That is a per-service decision (payments might pay it; clickstream should not), not a framework default.

| Scenario | Recovery point | Recovery time |
|---|---|---|
| Instance or zone failure inside a region | 0 for committed messages | Relay and consumers resume within 1 minute |
| Region failure, region recovers | Replication lag, delivered late after recovery | Your failover procedure |
| Region failure, storage destroyed | Replication lag, lost | Your failover procedure |
| Synchronous replication configured | 0 | Your failover procedure, plus higher commit latency every day |

Measure replication lag continuously and publish it as the recovery point you actually have. Region failover time depends on DNS, data-store promotion and runbooks, not on the framework.

## Failover procedure

1. Confirm the region is down, not merely slow (check `sinew.outbox.oldest_age` and broker health in the region, not one probe).
2. Promote the standby databases and brokers in the target region.
3. Move the home region of the affected cells in the cell map. Consumers in the new region start from the replicated positions.
4. Point the edge router at the new region.
5. When the old region returns, start its relays **before** re-enabling traffic there. They deliver the unreplicated tail; consumers deduplicate.
6. Move the home back during a quiet period, or keep it.

Run this as a rehearsal. The architecture's targets include "0 duplicate effects after the failed region recovers", which is only true if your handlers commit dedupe records with their effects.

## Configuration

| Key | Default | Meaning |
|---|---|---|
| `Cells:Cell` | none (cells off) | This deployment's cell ID |
| `Cells:Region` | none | This deployment's region; written to `originregion` |
| `Cells:MisroutedStatus` | `421` | HTTP status for requests owned by another cell |
| `Cells:HomeRegionSource` | `Catalog` | Where the home region per ordering key comes from: `Catalog` or `Router` |

## Limits

- Cells partition customer-owned data. Data that cannot be partitioned by customer (stock per SKU, the product catalog) needs its own partitioning and a shared route.
- A cross-cell request is a design smell. If one cell must read another's data often, the cell boundary is wrong.
- Topic counts and consumer groups multiply by cells. Check broker limits on the [transport page](/guide/transports/) before choosing a cell count.
- Cells are deferred in the delivery plan until a team needs them.

## Testing

The test host has no cells; `ICellRouter` is a plain class you can unit test. Test cross-region duplicate handling by delivering the same message twice with different `originregion` values:

```csharp
await using var host = await TestHost.StartAsync(s => s.AddInventoryModule());
var evt = new OrderPlaced(orderId, customerId, lines, 59.90m);
var messageId = Guid.CreateVersion7();

await host.DeliverAsync(evt, messageId: messageId, headers: new() { ["originregion"] = "australiaeast" });
await host.DeliverAsync(evt, messageId: messageId, headers: new() { ["originregion"] = "australiasoutheast" });

Assert.Single(host.Published<StockReserved>());
```

Failover itself is tested with chaos experiments in staging; see the [testing strategy](/design/testing-strategy).

## Related

- [Scale tiers](/guide/hyperscale/scale-tiers)
- [Multi-tenancy](/guide/multi-tenancy)
- [Partitioned sequential processing](/guide/messaging/partitioning)
- [End-to-end idempotency](/guide/durability/idempotency)
- [Observability](/guide/observability)
