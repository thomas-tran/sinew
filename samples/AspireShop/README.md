# AspireShop

An order API, an inventory consumer and a notification service with an order saga, started by a .NET Aspire AppHost. It shows the Sinew messaging features in one running system. The walk-through with the code is the [guide page](../../docs/guide/samples/aspire-shop.md). The architecture, the failure analysis and the decisions are on the [design page](../../docs/guide/samples/aspire-shop-design.md).

## Run it

Needs the .NET 10 SDK and Docker (Linux containers). The projects use the released Sinew packages from nuget.org (the version is `SinewSampleVersion` in `Directory.Packages.props`), as an application of yours would, so they build without the Sinew source.

```text
dotnet run --project samples/AspireShop/AspireShop.AppHost --launch-profile http
```

The dashboard is at <http://localhost:15099>. It lists the order API's address. To see the saga timeout in seconds instead of 15 minutes, and retention in seconds instead of days:

```text
dotnet run --project samples/AspireShop/AspireShop.AppHost --launch-profile http -- --Shop:Saga:OrderTimeout=00:00:25 --Shop:Retention:SentOutbox=00:01:00 --Shop:Retention:Interval=00:00:05
```

PostgreSQL and Azurite start empty on every run and nothing is stored on disk.

### Sign-in

The services have no identity provider. In the `Development` environment they accept a header (`X-Demo-Claims: sub=alice;scope=orders.write`), and in any other environment every protected route answers 401. This is a stand-in for a real sign-in and must not be used outside a developer machine.

## Try the scenarios

Use the order API address from the dashboard (`$ORDERS`) and the inventory address (`$INVENTORY`).

1. **Delivered once.** Place an order for a stocked SKU. It is confirmed, and `SKU-1` loses the quantity once.

   ```text
   POST $ORDERS/orders        Idempotency-Key: any-unique-text   X-Demo-Claims: sub=alice;scope=orders.write
   {"sku":"SKU-1","quantity":2,"customerEmail":"alice@example.com","shippingAddress":"1 Main Street"}
   GET  $ORDERS/orders/{orderId}                                 X-Demo-Claims: sub=alice;scope=orders.read
   GET  $INVENTORY/admin/stock/SKU-1                             X-Demo-Claims: sub=ops;role=inventory-admin
   ```

   Send the same `POST` again with the same key: the same `orderId` comes back and nothing is published twice.

2. **Quarantine and replay.** Order a SKU the catalog does not have (`SKU-NEW`). Inventory rejects the request and quarantines it. Add the product and replay it before the saga timeout:

   ```text
   GET  $INVENTORY/admin/quarantine                              X-Demo-Claims: sub=ops;role=inventory-admin   (active records; ?status=all for every state)
      The same from a terminal: SINEW_TOKEN='sub=ops;role=inventory-admin' sinew quarantine list --url $INVENTORY/admin/quarantine
   PUT  $INVENTORY/admin/products/SKU-NEW   {"onHand":10}        X-Demo-Claims: sub=ops;role=inventory-admin
   POST $INVENTORY/admin/quarantine/{quarantineId}/replay        X-Demo-Claims: sub=ops;role=inventory-admin
   ```

3. **Saga timeout.** Order an unknown SKU and do not replay it. When the timeout passes the order is `cancelled` with the reason `timeout`.

## Where each feature is

| Feature | Where |
|---|---|
| Outbox, consumer host, retention, key provider, health checks | `AspireShop.Common/ShopInfrastructure.cs` |
| Access control, idempotent POST, encrypted contract | `AspireShop.OrderApi` |
| Quarantine, replay, retry | `AspireShop.Inventory` |
| Saga with timeout, scheduling, batch handler | `AspireShop.Notifications` |
| OpenTelemetry, health endpoints | `AspireShop.ServiceDefaults` |
| PostgreSQL and Azurite containers | `AspireShop.AppHost` |
| Headless end-to-end test | `tests/AspireShop.Tests` |

## Tests

`tests/AspireShop.Tests` starts the three services in the test process against PostgreSQL and Azurite containers (Testcontainers) and checks: one delivery, an idempotent retry, quarantine then replay, the saga timeout, and retention. It does not go through the AppHost. Without a working Docker daemon the tests are skipped with the reason, not failed. Run without them using `--filter-not-trait "Category=Integration"`.

## What it does not do

- **Azure Service Bus is not run.** Its emulator image has a licence that is not open source, so it is neither pulled nor referenced. The guide page shows the Service Bus registration from a compiled sample, as configuration only.
- **Key Vault is not run.** Messages are encrypted with a random development key made by the AppHost. It is lost when the AppHost stops. `UseKeyVaultKeyProvider` is the replacement and was never run against a real vault.
- **No ordered processing.** Storage Queues has no per-key order and the adapter refuses an ordered subscription. Ordered processing needs Service Bus sessions.
- **No fan-out and no dead-letter queue.** A queue has one consumer, so each message goes to the one service that handles it. Rejected messages go to quarantine.
- **Nothing was run in a cloud.** Azurite is an emulator; throttling, latency and limits of a real storage account are not exercised.
- **The saga is not part of the consumer host.** The notification service hosts it with a consumer of its own, so the quarantine endpoints of the inventory service do not cover the saga's queue.
- `net10.0` only. It was not built or run for `net11.0`.
- Not published with Native AOT, and `IsAotCompatible` is not set.

## Packages and licences

The projects reference only Sinew projects. The other packages are Microsoft, MIT, Apache 2.0 or BSD, versions pinned in `Directory.Packages.props`: Aspire.Hosting.PostgreSQL (MIT), the OpenTelemetry packages (Apache 2.0), Testcontainers (MIT). Container images: `postgres` and Azurite, tags pinned. The licences of all 126 locked packages of the sample and its test were read from their `.nuspec` files: 90 MIT, 30 Apache-2.0, 2 BSD-3-Clause, and four by hand. Fractions (the AppHost only, through Aspire.Hosting) is a BSD licence in a text file, Npgsql uses the PostgreSQL licence (permissive, and already used by the Sinew PostgreSQL store), `System.Security.Cryptography.ProtectedData` points at the .NET MIT licence, and Microsoft.Testing.Extensions.CodeCoverage is already used by every test project here. The package list is the lock files, so a new transitive package shows in a diff.

## Restore notes

The AppHost is restored without locked mode (`RestoreLockedMode=false` in its project file). The Aspire 13 SDK takes the dashboard and the orchestrator (DCP) from NuGet packages chosen by the operating system, so the lock file records the platform it was written on (`win-x64`) and a locked restore on Linux would fail with NU1004. Its other package versions are still pinned by `Directory.Packages.props`. Every other project in the sample has a lock file that is the same on every platform. The AppHost is the only project that needs these two large packages (about 85 MB); the warning ASPIRE010 about that SDK model is suppressed in its project file for the same reason.
