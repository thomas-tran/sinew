---
title: "Configuration"
description: "How Sinew is configured in code with AddSinew and AddSinewMessaging, where each option is listed, and what the host checks at startup."
type: guide
area: dispatch
verified: 3a2d6c4
---

# Configuration

::: info Status
Built. Tested on .NET 10 and .NET 11. Checked against `SinewOptions`, `AddSinew`, `AddSinewMessaging` and the startup checks in `src/` at 3a2d6c4. Sinew has no `Sinew` configuration section: every option is set in code. The designed section, scale tiers and route options are not built; they are kept in [Configuration design](/design/configuration).
:::

Sinew is configured in code, in `Program.cs` or in the project that registers it. `AddSinew()` takes an optional callback for `SinewOptions`. `AddSinewMessaging(...)` takes a callback on `SinewMessagingBuilder`, which registers contracts, the store, the transport, the host, subscriptions and the options of each feature. Sinew binds nothing from `appsettings.json` on its own. If you want a value from configuration, read it with `IConfiguration` in your own code and pass it to the option.

For every option, its type and its default, see the [configuration reference](/reference/configuration). The two places that read an `IConfiguration` section you pass in are the encryption key providers ([encryption](/guide/security/encryption), [Key Vault](/guide/security/key-vault)).

## Quick start

The smallest configuration is no configuration. A service that only dispatches in-process needs `AddSinew()` and the generated module registration:

<<< @/../samples/DocSamples/GettingStarted.cs#wiring{csharp}

`AddSinew()` registers local dispatch only: no store, no transport, no outbox. A service that publishes or consumes messages also calls `AddSinewMessaging(...)` and registers a store and a transport; see [Publishing integration events](/guide/messaging/publishing-integration-events) and the [consumer host](/guide/messaging/consumer-host).

## Where each option is set

| What | Set with | Listed in |
|---|---|---|
| Nesting depth, default event publish strategy | `AddSinew(o => ...)` (`SinewOptions`) | [Configuration reference](/reference/configuration#sinewoptions-addsinew) |
| Contracts, destinations, store, transport | `AddSinewMessaging(m => ...)` | [Publishing integration events](/guide/messaging/publishing-integration-events), [stores](/guide/stores/), [transports](/guide/transports/) |
| Relay, host, retention, idempotency, recurring, trace context | `Configure...`, `UseHost`, `UseRetention` on the messaging builder | [Configuration reference](/reference/configuration) |
| Subscriptions, batches and sagas | `Subscribe(...)`, `SubscribeBatch<T>(...)`, `SubscribeSagas(...)` | [Consumer host](/guide/messaging/consumer-host), [batch processing](/guide/messaging/batch-processing), [lightweight sagas](/guide/messaging/lightweight-sagas) |
| Transport options | The callback of the transport's `Use...` method | [Configuration reference](/reference/configuration) |

Options that change generated code, such as behaviors and ordering, are not options at all: they are attributes and interfaces on your types, read by the source generator at build time. Rebuild to change them.

## Startup validation

Sinew checks the messaging setup when it is registered and when the host starts. The first problem throws an `InvalidOperationException` whose message says what is wrong and how to fix it, so the host never starts half configured.

When `AddSinewMessaging(...)` runs:

| Check | Example failure |
|---|---|
| It is called once | A second `AddSinewMessaging` call |
| A store and a transport are registered | No `UseInMemoryStore()`, `UsePostgreSql(...)` or other store |
| `UseRetention()` and `Subscribe(...)` come with `UseHost()` | `Subscribe(...)` in an app that does not call `UseHost()` |
| Every subscription reads a destination that a registered contract uses | A subscription to `inventory` with no contract routed there |
| A batch subscription collects a contract of its own destination | A batch of a type that is not registered for that destination |

When the host starts:

| Check | Example failure |
|---|---|
| `OrderedByKey` needs a transport that orders | An ordered subscription on Azure Storage Queues, or on Service Bus without sessions |
| A batch subscription fits the transport's batch limit | `MaxSize` times `MaxConcurrentBatches` above `TransportCapabilities.MaxBatchSize` |
| A batch subscription has a handler | No `IBatchHandler<T>` for the contract, or one from each of two modules |
| `QuarantineRejected` and `UseRetention()` have a store that supports them | `UseRetention()` with a store that does not implement `IRetentionStore` |

::: info Not built
A report that lists every problem at once, warnings that can stop the host, and checks of routes and dedupe retention against the manifest. The first problem found is the only one reported. See [Configuration design](/design/configuration).
:::

### Catching errors before deployment

Two checks run in CI without a broker:

- A test that builds and starts the host with the production registration. The registration checks run with any transport; the checks in the second table read the transport's capabilities, so they need the transport the service uses in production.
- `sinew manifest check` compares the routes, and who may call them, with the committed manifest:

```bash
dotnet build -c Release
sinew manifest check src/Orders.Api --baseline src/Orders.Api/sinew-manifest.json
sinew explain Shop.Orders.PlaceOrder src/Orders.Api
```

`sinew explain` prints one route's access and pipeline stages. See the [manifest guide](/guide/security/manifest) for the commands and their options.


## Limits

- There is no configuration reload. The store, transport and subscriptions are fixed for the life of the host; restart to change them.
- Provider packages are referenced at build time. You cannot add a transport by dropping an assembly next to the app.
- Not built: a `Sinew` configuration section, scale tiers, route patterns, error policies set through options, and tenancy options. See [Configuration design](/design/configuration).

## Related

- [Configuration reference](/reference/configuration)
- [Routing](/guide/messaging/routing)
- [Transports](/guide/transports/)
- [Stores](/guide/stores/)
- [Diagnostics and `explain`](/guide/diagnostics)
