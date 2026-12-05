# Payload encryption and data classification

`[Encrypted]` envelope-encrypts a message's payload before it is written to the outbox, so the body is ciphertext in the database, on the broker, in claim-check storage and in quarantine. `[PersonalData]` classifies properties that hold personal data; the classification drives redaction in logs and traces and analyzer SNW0601. Use both on any message that leaves the process and carries customer details.

## Quick start

```csharp
[Message("shipping.shipment-requested", Version = 1)]
[Encrypted]
public sealed record ShipmentRequested(
    [property: OrderingKey] Guid OrderId,
    [property: PersonalData] string RecipientName,
    [property: PersonalData] Address ShipTo,
    [property: PersonalData] string? Phone,
    IReadOnlyList<OrderLine> Lines) : IIntegrationEvent;
```

```csharp
builder.Services.AddSinew(o =>
{
    o.Encryption(e => e.UseAzureKeyVault(
        vault: new Uri("https://shop-orders-kv.vault.azure.net/"),
        keyName: "orders-messages"));
});
```

The consumer in Shipping configures the same key provider (with permission to unwrap only) and receives the decrypted record in its handler. Nothing changes in handler code.

::: warning
`Sinew.PersonalDataAttribute` has the same simple name as `Microsoft.AspNetCore.Identity.PersonalDataAttribute`. In projects that reference ASP.NET Core Identity, qualify it or add a `using` alias. The analyzer only recognises the Sinew attribute.
:::

## How it works

Encryption uses the standard envelope pattern:

1. When a message is staged, the framework takes a **data encryption key** (DEK, 256-bit) from a local cache, or generates one and asks the key provider to wrap it with the **key encryption key** (KEK) held in Key Vault or KMS.
2. The serialized payload is encrypted with AES-256-GCM using a fresh 96-bit nonce. The envelope's routing headers (type, ID, schema version, tenant, ordering key) are bound as associated data, so a ciphertext cannot be moved to another envelope.
3. The outbox row stores the ciphertext, the wrapped DEK and the KEK version. The relay sends those bytes unchanged.
4. The consumer unwraps the DEK (cached by its wrapped value), decrypts, verifies the tag and deserializes.

Headers stay readable, so brokers can route, partition and filter without the key. Only the payload is protected. Because the payload is encrypted once at staging and never re-serialized, the duplicate-conflict check still hashes identical bytes on every resend.

Key material never appears in the envelope in clear, in telemetry or in the manifest. The [threat model](/design/security) lists what encryption does and does not cover.

## Key providers

| Provider | Configure | Package | KEK reference |
|---|---|---|---|
| Azure Key Vault (or Managed HSM) | `e.UseAzureKeyVault(vault, keyName)` | `Sinew.Cloud.Azure` | Key name; version recorded per message |
| AWS KMS | `e.UseAwsKms("alias/orders-messages")` | `Sinew.Cloud.Aws` | Key ID, ARN or alias |
| Google Cloud KMS | `e.UseGoogleCloudKms("projects/shop/locations/global/keyRings/messages/cryptoKeys/orders")` | `Sinew.Cloud.GoogleCloud` | Crypto key resource name |
| Custom | `e.UseKeyProvider<TProvider>()` implementing `IKeyProvider` | `Sinew.Messaging` | Your choice |

Authenticate with the platform's workload identity (managed identity, IAM role, GKE workload identity); the providers use `DefaultAzureCredential`, the AWS SDK credential chain and Google application default credentials. Grant producers wrap (encrypt) and consumers unwrap (decrypt) permission on the key; neither needs key management rights.

Key rotation in the KMS is transparent: new DEKs are wrapped with the current KEK version, and old messages carry the version they were wrapped with, which stays usable until you disable it.

## Options

| Key | Default | Meaning |
|---|---|---|
| `Encryption:Provider` | `None` | `AzureKeyVault`, `AwsKms`, `GoogleCloudKms` or `Custom` |
| `Encryption:KeyId` | none | KEK name, ARN or resource name |
| `Encryption:PerTenantKeys` | `false` | Use the tenant catalog's key for each tenant's messages |
| `Encryption:DataKeyCacheTtl` | `00:05:00` | How long one DEK is reused for new messages |
| `Encryption:DataKeyMaxMessages` | `10000` | Rotate the DEK after this many messages, whichever comes first |
| `Encryption:UnwrapCacheSize` | `1000` | Unwrapped DEKs kept in memory on the consumer |

With the defaults, a busy producer makes about one KMS wrap call every five minutes per instance, and a consumer one unwrap per distinct DEK. KMS latency and quotas therefore do not sit on the message path.

## Per-tenant keys

In the marketplace, large brands can bring their own key. Turn on per-tenant keys and put each tenant's KEK in the [tenant catalog](/guide/multi-tenancy):

```csharp
o.Encryption(e =>
{
    e.UseAzureKeyVault(new Uri("https://shop-orders-kv.vault.azure.net/"), keyName: "orders-messages");
    e.PerTenantKeys();     // tenants without a key in the catalog use "orders-messages"
});
```

The DEK cache is partitioned by tenant, so a DEK wrapped for `seller-42` is never used for `seller-7`. A tenant's key can live in its own vault and region, which keeps encrypted data under that tenant's residency rules.

## Crypto-shredding

When a tenant offboards, or a regulator requires erasure of data you cannot find and delete row by row, destroy the tenant's KEK. Every message, outbox row, quarantined payload and claim-check blob encrypted under it becomes unreadable at once, wherever copies exist (broker retention, backups, replicas).

The offboarding workflow does it in order:

1. Pause the tenant's relay and drain its outbox.
2. Export the tenant's data if the contract requires it.
3. Delete the tenant's rows on schedule.
4. Disable, then after the KMS's waiting period delete, the tenant's KEK.

Messages that arrive afterwards for that tenant fail to decrypt and are quarantined with reason `KeyUnavailable`; they are not retried. Crypto-shredding only works for data that was encrypted: use `[Encrypted]` from the start on messages that carry a tenant's customers' personal data.

## Classification and redaction

`[PersonalData]` maps to a data classification in `Microsoft.Extensions.Compliance`. Sinew uses it in three places:

| Where | What happens to a `[PersonalData]` property |
|---|---|
| Logs and traces | Redacted through the registered redactor before it is written. By default message property values are not logged at all; a property opted in with `[Audited]` is logged, redacted if it is also personal data |
| Audit records | Redacted the same way; the audit record keeps the route, caller and outcome |
| Quarantine browsing | Hidden in the admin API and CLI unless the operator holds the `Sinew.PersonalData` policy |

Register a redactor for the classification. Hashing keeps values correlatable without exposing them:

```csharp
builder.Services.AddRedaction(r =>
{
    r.SetRedactor<ErasingRedactor>(new DataClassificationSet(SinewTaxonomy.PersonalData));
    // or, to correlate: r.SetHmacRedactor(o => { o.Key = keyFromVault; o.KeyId = 1; }, new DataClassificationSet(SinewTaxonomy.PersonalData));
});
```

If no redactor is registered, Sinew uses an erasing redactor for personal data, so the safe outcome is the default.

Payment card data never belongs in a message, encrypted or not. Send the payment provider's token instead.

## Claim-check encryption

Payloads above the transport's size limit go through [claim check](/guide/durability/claim-check): the body is uploaded to blob storage and the envelope carries a reference.

- For an `[Encrypted]` message, the body is already ciphertext when it is uploaded, so the blob store never sees plaintext.
- For other messages, claim-check bodies are still encrypted with the configured key provider. In the `Production` environment the host refuses to start when claim check is enabled and no key provider is configured.
- Blob lifetime follows `ClaimCheck:Retention`; deleting a tenant's KEK also makes their claim-check blobs unreadable.

## SNW0601

Analyzer SNW0601 (warning) fires when a message on a transport route has at least one `[PersonalData]` property but is not `[Encrypted]`:

```csharp
[Message("loyalty.points-awarded", Version = 1)]
public sealed record PointsAwarded(Guid CustomerId, [property: PersonalData] string Email, int Points)
    : IIntegrationEvent;
// SNW0601: 'PointsAwarded' is routed to a transport and carries personal data (Email) but is not [Encrypted].
// Code fix: Add [Encrypted]
```

It does not fire for in-process messages (`IEvent`, local commands and queries), which never leave the process. Better than suppressing it: remove the personal data from the message and let the consumer look it up by ID.

## Limits

- Encryption adds 28 bytes (nonce and tag) plus the wrapped DEK (about 300 to 600 bytes depending on the KMS) per message, which counts against the transport's size limit.
- Encrypted payloads cannot be filtered by content on the broker. Filter on headers or topics instead.
- Projection replays and redrives need the key. Keep KEK versions enabled for at least the replay horizon (dedupe retention, 7 days by default) plus quarantine retention.
- A KMS outage blocks new DEK creation after the cache expires. Producers then fail the command (nothing is staged). Consumers treat a failed unwrap as transient and retry with backoff; they do not quarantine. Only a key that is disabled or deleted leads to `KeyUnavailable`.

## Testing

The test host uses an in-memory key provider, so encryption runs in every test. To check classification and redaction:

```csharp
await using var host = await TestHost.StartAsync(s => s.AddShippingModule());
await host.ExecuteAndWaitAsync(() => host.DeliverAsync(shipmentRequested).AsTask());

Assert.DoesNotContain(host.Logs, l => l.Message.Contains(shipmentRequested.RecipientName));
```

To test crypto-shredding, call `host.Keys.Destroy("seller-42")` and assert that the next message for that tenant is quarantined with reason `KeyUnavailable`.

## Related

- [Claim check](/guide/durability/claim-check)
- [Multi-tenancy](/guide/multi-tenancy)
- [Observability](/guide/observability)
- [Analyzer reference](/reference/analyzers)
- [Threat model](/design/security)
