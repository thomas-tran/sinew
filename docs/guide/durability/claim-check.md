# Claim check

Claim check stores a large message body in blob storage and sends a small envelope that carries a reference to it. Sinew applies it automatically when a payload would exceed the transport's message size limit, so a `ProductImportBatch` with 5,000 lines, or a support transcript attached to an AI job, travels over Service Bus or Kafka without you changing the message type.

Use it for occasional large messages. If most messages on a route are large, send a reference in the message yourself (a document ID) and let the consumer fetch the data; that is cheaper and easier to reason about.

## Quick start

Reference the cloud package for your platform and name a storage account, bucket or container.

```csharp
builder.Services.AddSinew(o =>
{
    o.UsePostgreSql(connectionStringName: "Catalog");
    o.AddTransport("events", t => t.UseKafka("Kafka"));
    o.Route("catalog.*").To("events");

    o.ClaimCheck(c =>
    {
        c.UseAzureBlobStorage(connectionStringName: "ClaimChecks", container: "claim-checks");
        // AWS:          c.UseAmazonS3(bucket: "shop-claim-checks");
        // Google Cloud: c.UseGoogleCloudStorage(bucket: "shop-claim-checks");
    });
});
```

```json
{
  "Sinew": {
    "ClaimCheck": {
      "Provider": "AzureBlobStorage",
      "ConnectionStringName": "ClaimChecks",
      "Container": "claim-checks",
      "RetentionDays": 30
    }
  }
}
```

No change to the message or handler:

```csharp
[Message("catalog.product-import-batch", Version = 1)]
public sealed record ProductImportBatch(Guid ImportId, IReadOnlyList<ProductRow> Rows) : IIntegrationEvent;

public sealed class ApplyProductImport(CatalogDb db) : IEventHandler<ProductImportBatch>
{
    public async ValueTask HandleAsync(ProductImportBatch batch, CancellationToken ct) { /* rows are already here */ }
}
```

## How it works

1. **At staging**, after the payload is serialized, the framework compares its size plus the envelope with the route's threshold.
2. If it is larger, the body is encrypted and uploaded to blob storage **before** the outbox row is written. The outbox row stores the envelope with a `claimcheck` extension: the blob URI, the SHA-256 of the stored bytes and the original length.
3. The relay sends the small envelope like any other message.
4. The consumer host sees the extension, checks the declared length against its size limit, downloads the blob, verifies the hash, decrypts it, and then deserializes. The handler receives the full message.

Uploading at staging, not at relay time, keeps outbox rows small. That matters for every store: CDC decodes whole rows, Cosmos DB limits a transactional batch to 2 MB, and a DynamoDB transaction to 4 MB. The trade-off is that the request path now depends on blob storage for large messages only.

The envelope still carries every routing header (type, tenant, ordering key, topic), so routing, ordering and dedupe work without downloading the body. The dedupe payload hash covers the stored bytes, so `IdConflict` detection still works.

## Thresholds per transport

The threshold is the transport's message limit minus a reserve for headers and envelope (`HeaderReserveBytes`, default 16 KiB). Limits as of the architecture's fact check:

| Transport | Message limit | Default threshold |
|---|---|---|
| Google Pub/Sub | 10 MB data; 100 attributes | 10 MB − reserve |
| Amazon SQS | 1 MiB (since August 2025); 10 messages per batch | 1 MiB − reserve |
| Amazon SNS | 256 KiB by default, configurable to 1 MiB | Follows each topic's configured size |
| Azure Service Bus | 256 KB Standard; Premium 1 MB by default, up to 100 MB over AMQP | Follows the entity's configured maximum |
| Kafka | About 1 MB by default (`message.max.bytes`) | Follows the topic's configured maximum |
| Azure Event Hubs | 1 MB | 1 MB − reserve |

The adapter reads the configured maximum where the broker exposes it (Service Bus entity settings, SNS topic attributes, Kafka topic config) and falls back to the default limit otherwise. Override it per transport when your topology differs:

```csharp
o.ClaimCheck(c =>
{
    c.UseAmazonS3(bucket: "shop-claim-checks");
    c.MaxInlineBytes("notifications", 200 * 1024);   // SNS topic left at 256 KiB
});
```

The Service Bus emulator caps messages at 256 KB, so test the claim-check path against a real namespace if production uses Premium with larger messages.

## Storage per cloud

| Cloud | Store | Package | Identity | Notes |
|---|---|---|---|---|
| Azure | Blob Storage | `Sinew.Cloud.Azure` | Managed identity with *Storage Blob Data Contributor* on the container (producers) and *Reader* (consumers) | Use a lifecycle management rule for cleanup |
| AWS | S3 | `Sinew.Cloud.Aws` | IAM role (EKS Pod Identity or IRSA) with `s3:PutObject` / `s3:GetObject` on the prefix | Use an S3 lifecycle expiration rule |
| Google Cloud | Cloud Storage | `Sinew.Cloud.GoogleCloud` | Workload Identity Federation; `roles/storage.objectCreator` and `objectViewer` | Use an Object Lifecycle `age` rule |

Producer and consumer must reach the same store. For cross-cloud flows, the consumer's workload identity needs read access to the producer's bucket, or you put both on a shared store.

Blobs are written under `{tenant}/{yyyy}/{MM}/{dd}/{messageId}`, with `_shared` for messages without a tenant. The tenant prefix makes per-tenant offboarding and residency rules simple, and the date makes lifecycle rules cheap.

## Encryption

Claim-check blobs are always encrypted on the client before upload, whether or not the message is `[Encrypted]`:

- A fresh AES-256-GCM data key encrypts the body.
- The data key is wrapped by your key in Key Vault, AWS KMS or Cloud KMS, and the wrapped key is stored in the blob's metadata.
- Cloud KMS encrypts at most 64 KiB directly, which is one reason the framework always uses a local data key (envelope encryption) rather than sending the body to the key service.
- With per-tenant keys (see [multi-tenancy](/guide/multi-tenancy#encryption-and-residency)), the tenant's key wraps the data key, so destroying a tenant's key makes its claim-check blobs unreadable.

Server-side encryption on the storage account or bucket is still recommended; it protects against a different threat (lost disks), not against someone with read access to the bucket.

```csharp
o.ClaimCheck(c =>
{
    c.UseAzureBlobStorage(connectionStringName: "ClaimChecks", container: "claim-checks");
    c.KeyUri = new Uri("https://shop-kv.vault.azure.net/keys/claim-check");
});
```

See [payload encryption](/guide/security/encryption) for key rotation and data classification.

## Retention and cleanup

The framework never deletes a blob after a consumer reads it. A topic can have several subscribers, and a message can be replayed from quarantine or from a retained Kafka offset weeks later. Cleanup is by storage lifecycle rule, by age.

**Rule: claim-check retention must be at least the longer of quarantine retention and the route's replay horizon.** Otherwise a replay fails with `ClaimCheckMissing`. With the defaults (quarantine 30 days, dedupe 7 days), `RetentionDays` defaults to 30. The startup check that compares dedupe retention with broker horizons also compares claim-check retention and warns when it is shorter.

Azure lifecycle management rule:

```json
{
  "rules": [
    {
      "name": "expire-claim-checks",
      "enabled": true,
      "type": "Lifecycle",
      "definition": {
        "filters": { "blobTypes": [ "blockBlob" ], "prefixMatch": [ "claim-checks/" ] },
        "actions": { "baseBlob": { "delete": { "daysAfterCreationGreaterThan": 30 } } }
      }
    }
  ]
}
```

S3 lifecycle configuration:

```json
{
  "Rules": [
    { "ID": "expire-claim-checks", "Status": "Enabled", "Filter": { "Prefix": "" }, "Expiration": { "Days": 30 } }
  ]
}
```

`dotnet sinew topology --format bicep|terraform` emits the lifecycle rule with the bucket or container when claim check is configured.

Blobs from rolled-back transactions are orphans: the upload happened, the outbox row did not commit. Nothing references them, and the lifecycle rule removes them with everything else.

## Options

| Key (`Sinew:ClaimCheck:*`) | Default | Meaning |
|---|---|---|
| `Provider` | none (claim check off) | `AzureBlobStorage`, `AmazonS3`, `GoogleCloudStorage`, `InMemory` |
| `ConnectionStringName` / `Bucket` / `Container` | none | Where blobs go |
| `HeaderReserveBytes` | `16384` | Bytes kept free for headers when computing the threshold |
| `RetentionDays` | `30` | Expected lifecycle age; used by the startup check and emitted topology |
| `KeyUri` | none (uses the service's default data-protection key) | Key that wraps data keys |
| `MaxDownloadBytes` | `104857600` (100 MiB) | Consumer refuses larger declared lengths before downloading |

If claim check is not configured and a payload exceeds the threshold, `PublishAsync` throws `MessageTooLargeException` at staging, inside the handler, so the business transaction rolls back rather than staging a message that can never be sent.

## Failure behaviour

| Failure | Behaviour |
|---|---|
| Blob storage unavailable at staging | The upload fails, `PublishAsync` throws, and the business transaction rolls back. Small messages on the same route are unaffected |
| Upload succeeds, transaction rolls back | Orphan blob; removed by the lifecycle rule |
| Blob storage unavailable at the consumer | Transient failure; the route's retry policy applies |
| Blob deleted or expired before consumption | Quarantined as `ClaimCheckMissing` |
| Hash mismatch | Quarantined as `IdConflict`; the blob was modified or replaced |
| Declared length over `MaxDownloadBytes` | Rejected before download and quarantined as `Invalid` |
| Key disabled or not reachable | Quarantined as `DecryptionFailed` after retries |
| Tenant offboarded and key destroyed | Blobs are unreadable by design (crypto-shredding) |

## Testing

The test host uses an in-memory claim-check store. Lower the threshold to force the path in a test:

```csharp
await using var host = await TestHost.StartAsync(s =>
{
    s.AddCatalogModule();
    s.ConfigureSinew(o => o.ClaimCheck(c =>
    {
        c.UseInMemory();
        c.MaxInlineBytes("events", 1024);
    }));
});

await host.ExecuteAndWaitAsync(() => host.SendAsync(new ImportProducts(importFile)));

host.Published<ProductImportBatch>().Should().ContainSingle(b => b.Rows.Count == 5000);
```

The transport conformance kit sends payloads just below and just above each adapter's threshold, and deletes the blob before consumption to check the `ClaimCheckMissing` path.

## Related

- [Durable messaging](/guide/durability/)
- [Payload encryption](/guide/security/encryption)
- [Transports overview](/guide/transports/)
- [Amazon SQS and SNS](/guide/transports/amazon-sqs-sns)
- [Azure](/guide/cloud/azure), [AWS](/guide/cloud/aws), [Google Cloud](/guide/cloud/google-cloud)
- [Quarantine](/guide/durability/quarantine)
