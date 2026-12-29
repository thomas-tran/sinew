---
title: Claim check
description: Send payloads that are too large for the broker through Azure Blob Storage, or a store of your own, and get them back before the handler runs.
type: guide
area: durability
verified: develop 931c6cd
---

# Claim check

::: info Status
Built. New in `1.1.0-rc.1`. Tested on .NET 10 and .NET 11. Verified against: in-memory stores in tests, and Azurite for `Sinew.ClaimCheck.AzureBlob`. Not verified: a real storage account, Entra ID sign-in, lifecycle rules, throughput. Not built: encryption of its own (use [message encryption](/guide/security/encryption)), deletion of blobs, a store for Amazon S3 or Google Cloud Storage. Decision record: [ADR M19](/adr/M19-claim-check).
:::

A broker refuses a message above its size limit: 48 KiB for [Azure Storage Queues](/guide/transports/azure-storage-queues), 256 KiB for [Azure Service Bus](/guide/transports/azure-service-bus) by default. The outbox row then blocks its shard. With a claim check the sender puts a large payload in a store and sends a small message that refers to it. The receiver fetches the payload before it reads the message, so your handler sees no difference.

Prefer a small message with an identifier where you can. Use a claim check when the content must travel with the message.

## Prerequisites

- `Sinew.Messaging` with a store and a transport.
- `Sinew.ClaimCheck.AzureBlob` and a blob container that exists, with public access off. Sinew does not create the container.
- The same container for the senders and every service that receives the messages.

| Service | Role on the container |
|---|---|
| Sends large messages | Storage Blob Data Contributor |
| Only receives them | Storage Blob Data Reader |

## Steps

### 1. Register the store

<<< @/../tests/Sinew.ClaimCheck.AzureBlob.Tests/DocSamples/ClaimCheckSamples.cs#register-claim-check{csharp}

Leave the credential out to use `DefaultAzureCredential`. An overload takes a function that creates the `BlobContainerClient`, for Azurite or an account that cannot use Entra ID. The URI overload refuses a shared access signature.

The host checks at the start that the container exists and that it can be read. A missing container or role stops the start.

### 2. Raise the receive limit

`MaxPayloadBytes` limits what a receiver accepts, 1 MiB by default, and applies to the stored payload too. A larger one is rejected as `Oversize` before it is fetched. The payload is held in memory, so the limit times the concurrency of the consumer bounds that memory.

### 3. Expire the blobs

Sinew never deletes a payload. A message can be delivered again, read by several subscriptions or replayed from the quarantine, and Sinew cannot know which was the last. Add a lifecycle rule to the container that deletes blobs by the days since modification. Make it longer than all of these together:

- the time a message can wait in the outbox and on the broker, its dead-letter queue included;
- the longest retry delay;
- the time you want to be able to replay a message that a broker still holds.

A message that is already in the quarantine carries its payload, so it does not need the blob.

### 4. Exclude readers that are not Sinew

The reference is a header that only Sinew follows. Call `options.Exclude(destination)` for a destination that another system reads. A payload that is too large then fails to send, instead of arriving there as an empty message.

## Expected result

A small message is sent as before, with no call to the store. A large one is stored under the SHA-256 of its bytes, crosses the broker with an empty body and the header `sinew-claimcheck`, and reaches the handler whole. The counter `sinew.claimcheck.payloads` counts both sides.

## Configuration

| Option | Default | Range | Effect |
|---|---|---|---|
| `ClaimCheckOptions.Threshold` | `null` | 0 or more bytes | The largest payload that stays in the message. `null` stores only what the transport could not carry: its limit less 16 KiB for headers. A higher value is lowered to that |
| `ClaimCheckOptions.Exclude(destination)` | none | A destination name | Never stores the payloads of this destination |
| `SinewMessagingBuilder.MaxPayloadBytes` | 1048576 | 1 or more | The largest payload a receiver accepts |

The relay stores a payload when it sends, inside the time limit of a send, which is half of `RelayOptions.LeaseTtl` (15 seconds by default). Raise `LeaseTtl` if your payloads need longer to upload.

## Behaviour under failure

| Failure | What the framework does | What you see | What you do |
|---|---|---|---|
| The store cannot be reached when sending | The send fails and the row stays in the outbox. The shard backs off | `sinew.claimcheck.payloads` with `store`, `failed` | Restore the store |
| The transaction rolls back | Nothing was stored | Nothing | Nothing |
| The store cannot be reached when receiving | The message is retried by the failure policy | `restore`, `failed` | Restore the store |
| The blob is gone | Rejected as `ClaimCheckMissing` | `restore`, `refused` | Make the lifecycle rule longer. The payload is lost unless the sender has it |
| The bytes are not the ones that were sent | Rejected as `ClaimCheckMismatch` | `restore`, `refused` | Find out who can write to the container |
| The header is malformed, or the message also has a body | Rejected as `InvalidClaimCheck` | `restore`, `refused` | Find out who publishes to the destination |
| The receiver has no claim-check store | Rejected as `ClaimCheckNotConfigured` | Log and quarantine | Register the store, then replay the message |

## Security considerations

- A payload of a contract that is not [encrypted](/guide/security/encryption) is stored in clear, and stays until your rule deletes it. That is longer than it would stay on a broker. Encrypt contracts that hold personal data. An encrypted contract is stored as ciphertext, under the hash of the ciphertext.
- The receiver checks the length and the SHA-256 of what it fetched, so a changed blob is refused. This does not prove who sent the message: someone who can publish to the broker and write to the container controls both sides. Only encryption authenticates the content.
- The reference holds no address. A receiver looks only in its own container, so a forged message cannot make it call another host.
- A person who can read the container can read every payload that is not encrypted. Give the container to these services only.

## Another storage service

Implement `IClaimCheckStore` (two methods) and pass it to `UseClaimCheck`. Derive a test class from `ClaimCheckStoreConformanceTests` in `Sinew.Testing.Conformance` to check it.

## Limits

- `MessageConsumer` and `OutboxRelay` created by hand do not use the claim check. Only the ones the host runs do.
- `StageOptions.ClaimCheck` is something else: a pointer to a body your own code stored, which Sinew carries and never follows ([wire profiles](/guide/messaging/wire-profiles-and-interop)).

## Related

- [Outbox and relay](/guide/messaging/outbox-and-relay)
- [Quarantine](/guide/durability/quarantine)
- [Azure](/guide/cloud/azure)
- [Metrics](/reference/metrics)
