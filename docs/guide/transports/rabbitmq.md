# RabbitMQ

The RabbitMQ adapter maps integration events to topic exchanges and remote commands to queues, with quorum queues by default. Use it on-premises, in stores and warehouses that run their own broker, or on AWS through Amazon MQ for RabbitMQ. Moving the e-commerce `payments` route from Service Bus to RabbitMQ is a configuration change; feature code stays the same.

## Quick start

```bash
dotnet add package Sinew.Transport.RabbitMQ
```

```json
{
  "ConnectionStrings": {
    "Payments": "Server=sql-onprem;Database=payments;Integrated Security=true;TrustServerCertificate=true",
    "RabbitMq": "amqps://rabbit.shop.internal:5671/shop"
  },
  "Sinew": {
    "ServiceName": "payments",
    "Store": { "Provider": "SqlServer", "ConnectionStringName": "Payments" },
    "Transports": {
      "commands": { "Provider": "RabbitMq", "ConnectionStringName": "RabbitMq" }
    },
    "Routes": { "payments.*": "commands" }
  }
}
```

```csharp
o.AddTransport("commands", t => t.UseRabbitMq("RabbitMq"));
o.Route("payments.*").To("commands");
```

The `AuthorizePaymentHandler` from the [Service Bus page](/guide/transports/azure-service-bus) runs unchanged.

## When to use it

| Good fit | Poor fit |
|---|---|
| On-premises or edge sites with their own broker | Replayable history (use Kafka, or RabbitMQ Streams outside this adapter) |
| Commands and moderate event fan-out with routing-key filters | Per-key order across competing consumers without sharding |
| Teams that already operate RabbitMQ | Tens of thousands of messages per second per service with dedupe |

## Authentication

| Environment | Approach |
|---|---|
| Self-hosted, on-premises | A RabbitMQ user per service per vhost, password from your secret store through `ConnectionStrings`; or x509 client certificates over TLS |
| Amazon MQ for RabbitMQ | Broker users; credentials in Secrets Manager, read through the configuration provider. The workload's IAM role grants read access to the secret |
| Azure or Google Cloud (self-hosted or marketplace) | Users per vhost; password in Key Vault or Secret Manager |
| Local container | Default development user |

Give each service a user with write permission only on the exchanges it publishes to and read permission only on its own queues. This is the RabbitMQ equivalent of topic ACLs and prevents a forged producer on a shared exchange.

## Options

| Key | Default | Meaning |
|---|---|---|
| `ConnectionStringName` | Required | AMQP URI including vhost |
| `QueueType` | `Quorum` | `Quorum` or `Classic` for provisioned queues |
| `PrefetchCount` | `32` | Unacknowledged messages per consumer |
| `PublisherConfirmBatch` | `100` | Messages per publisher-confirm batch |
| `DelayedDelivery` | `Auto` | `Auto` uses native quorum delays on 4.4+, otherwise TTL + dead-letter exchange; `Store` keeps all delays in the store |
| `SingleActiveConsumer` | `Auto` | `Auto` enables it on sharded and ordered queues |
| Common keys | See [transports](/guide/transports/) | `AutoProvision`, `MaxMessageBytes` (default 1 MiB), `MaxLeaseRenewal` |

`MaxMessageBytes` defaults to 1 MiB because RabbitMQ's limit is set by broker configuration. Set it to match your broker's configured maximum if you need larger messages inline.

## Topology mapping

| Logical element | RabbitMQ |
|---|---|
| Integration event family `orders` | Topic exchange `orders` |
| Remote command family `payments` | Queue `payments-commands` bound to the default exchange |
| Subscribing service `inventory` | Queue `inventory.orders` bound to exchange `orders` |
| Topic template `pricing.{Region}.{Category}` | Routing key `pricing.au.electronics` on exchange `pricing` |
| `[Subscribe("pricing.au.*")]` | Binding pattern `pricing.au.*`; `pricing.#` for multi-level |
| Broadcast to all instances | Exclusive, auto-delete queue per instance |
| Sharded route `.Sharded(16)` | Queues `orders-00` … `orders-15`, each with single active consumer |
| Native dead letters | A dead-letter exchange per vhost, mirrored into quarantine |

Envelope fields map to AMQP properties and headers through the CloudEvents AMQP binding: `message-id` is the message ID, the routing key carries the resolved topic, and trace context travels in `traceparent`.

## Ordering

Classic and quorum queues with competing consumers do not keep per-key order. The adapter offers two native options, and startup picks one for every ordered route:

| Option | How | Trade-off |
|---|---|---|
| Single active consumer per queue | One consumer receives; others stand by | Order kept for the whole queue; throughput of one consumer |
| Sharded publishing | `o.Route("orders.*").To("events").Sharded(16)`: the relay hashes the ordering key to one of 16 queues, each with single active consumer | Order per key, parallelism up to the shard count |

```csharp
// Every lifecycle event for one order runs in sequence, across 16 shards
o.Ordering.ByMessage<IOrderEvent>(e => e.OrderId);
o.Route("orders.*").To("events").Sharded(shards: 16);
```

Shards are leased to instances through the framework's lease and fencing service, so a scale-out moves shards with a drain handoff and a slow former owner cannot commit late. Inside each shard, the consumer host still runs one lane per key, so a slow order delays only itself.

An ordered route without sharding and without single active consumer fails startup:

```text
Route 'orders.*' requires ordering by 'OrderId', but transport 'events' (RabbitMq, classic queue)
cannot order across competing consumers. Add .Sharded(n) to the route, or move it to a transport
that orders by key.
```

Analyzer SNW0302 rejects a `Requeue` error action on an ordered route: putting a message at the back of the queue breaks its key's order. Use `ThenSchedule(...)`, which parks the key.

## Delayed delivery

| Broker | Mechanism the adapter uses |
|---|---|
| RabbitMQ 4.4+, quorum queues | Native delayed messages |
| RabbitMQ 4.3, quorum queues | Native delayed retry for redelivery; scheduled sends use TTL + dead-letter exchange |
| Classic queues, older versions, Amazon MQ (4.2–4.3) | TTL + dead-letter exchange, or the store |

The delayed-message plugin is archived and is not used. In every case the store owns the schedule: scheduled messages are outbox rows with a due time, cancellable in the business transaction, and the broker only holds the final hop within `ScheduleHandOffWindow`.

## Dedupe

Classic and quorum queues have no duplicate detection. Streams have publisher dedupe, but this adapter uses queues, and Amazon MQ has no streams. The consumer's dedupe record (inbox by default) is the only dedupe, which is exactly what the framework assumes everywhere. Publisher confirms make the relay mark a row as sent only after the broker accepted it.

## Dead letters and quarantine

Each provisioned queue gets a dead-letter exchange. The framework decides when a message is poison and quarantines it in the store; messages the broker dead-letters on its own (rejected by policy, expired) are read back into quarantine. Replay is a re-publish with the original message ID, so dedupe still applies.

## Long handlers

`consumer_timeout` defaults to 30 minutes and is enforced only on quorum queues from 4.3. A handler that runs past it loses its channel and the message is redelivered. The adapter tracks elapsed time and cancels the handler before the timeout, so the transaction rolls back cleanly instead of committing after the broker has already redelivered. Keep handlers well below the timeout, or move long work to a [workflow](/guide/workflows).

## Message size and claim check

Payloads above `MaxMessageBytes` go through [claim check](/guide/durability/claim-check) to blob storage reachable from both producer and consumer. On-premises sites without cloud storage can use an S3-compatible store.

## Amazon MQ for RabbitMQ

| Fact | Consequence |
|---|---|
| RabbitMQ 4.2 and 4.3 only, on `mq.m7g` instances | No native delayed messages (4.4); delays use TTL + dead-letter exchange or the store |
| No streams | No publisher dedupe; inbox dedupe as everywhere else |
| Broker users, not IAM, for AMQP | Keep passwords in Secrets Manager |

## Multi-tenancy

Default: a shared vhost with the tenant in the envelope. Optional: a vhost per tenant, given by the tenant catalog, with a user per tenant per service. A queue per tenant is avoided: queue counts grow with tenants.

## Local development

```csharp
// AppHost
var rabbit = builder.AddRabbitMQ("RabbitMq").WithManagementPlugin();
builder.AddProject<Projects.Payments>("payments").WithReference(rabbit);
```

`AutoProvision` declares exchanges, queues and bindings on startup in Development. Use the management UI to inspect bindings derived from `[Subscribe]` patterns.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Broker unavailable | Relay backs off; outbox rows stay Ready; consumers reconnect with backoff |
| Channel closed mid-handler | Handler cancelled, transaction rolled back, message redelivered |
| Publisher confirm not received | Row stays Claimed until the lease expires, then is resent with the same ID |
| Shard owner crashes | Lease expires; another instance takes the shard; fencing stops late commits |
| `consumer_timeout` exceeded | Adapter cancels the handler first; if the broker closes the channel anyway, the message is redelivered and dedupe absorbs any commit |

## Testing

Feature tests use the in-memory transport. The conformance kit runs the adapter against a RabbitMQ container with classic and quorum queues, sharded and single-active-consumer ordering, and topic binding patterns.

## Limits

| Limit | Value |
|---|---|
| Native per-key order across consumers | None; single active consumer or sharding |
| Native dedupe | None on queues |
| `consumer_timeout` | 30 minutes default; quorum queues from 4.3 |
| Message size | Broker-configured; adapter default 1 MiB |

## Related

- [Transports overview](/guide/transports/)
- [Partitioned sequential processing](/guide/messaging/partitioning)
- [Topics and broadcast](/guide/messaging/topics-and-broadcast)
- [Error handling](/guide/handlers/error-handling)
- [AWS reference architecture](/guide/cloud/aws)
