---
title: "M19: Claim check for large payloads"
description: Decision on when a large payload is stored, how the reference is built and checked, and why Sinew never deletes a stored payload.
type: design
area: messaging
verified: develop 931c6cd
---

# M19: Claim check for large payloads

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: in-memory stores and Azurite. Not verified: a real storage account, Entra ID sign-in, a lifecycle rule. Not built: deletion of payloads, stores for other clouds.
:::

**Status:** Proposed by the implementer on 2026-12-25 and implemented; not reviewed by the product owner · **Roadmap:** section 3, new adapters and stores · **Scope:** `src/Sinew.Messaging/ClaimChecks`, `src/Providers/Sinew.ClaimCheck.AzureBlob`, `ClaimCheckStoreConformanceTests`

## Context

A payload above the limit of the broker cannot be sent, and its outbox row blocks the shard. The [earlier design](/design/envelope-and-codecs) uploaded the payload at staging, inside the caller's transaction, and named the blob after the tenant, the date and the message ID.

## Decisions

### 1. The payload is stored at send, not at staging

| Option | For | Against |
|---|---|---|
| **A. The relay stores it when it sends (chosen)** | A rollback leaves nothing behind. The request does not wait for the store. An outage of the store delays delivery and nothing else | The outbox holds the whole payload until it is sent |
| B. Stage uploads before the insert (the earlier design) | A small outbox row | A rollback leaves an orphan. The business transaction waits for, and fails with, the blob service |

Option B matters for a message store with a small item limit. A Cosmos DB item holds 2 MB, so the outbox bounds the payload there. That is documented, not solved.

### 2. The name is the SHA-256 of the bytes

The header `sinew-claimcheck` is `sha256:<64 hex digits>;<length>`. It has no address and no tenant.

- A retry stores the same bytes under the same name, so sending again is safe.
- The receiver checks what it fetched against the reference.
- The receiver chooses the container. A forged reference cannot point it at another host, which a URL in the header could.

Two messages with equal bytes share one blob. That is safe because nothing deletes a blob for one message. It also shows someone who can list the container that two messages are equal.

### 3. Sinew never deletes a payload

A message is delivered at least once, may have several subscriptions, and may be replayed from a dead-letter queue. No component knows the last read. A lifecycle rule of the storage service does the job, and storing a payload again restarts its age.

### 4. The payload is restored before the message is read

The consumer fetches the payload before the wire profile, the size check, deduplication and decryption, so each of them sees the message as if it had come whole. The quarantine stores the restored payload, so a replay does not need the blob. The receive limit is checked against the length in the reference before anything is fetched.

A store that answers "no such payload" is final: `ClaimCheckMissing`. A store that cannot answer is an exception, which the failure policy retries.

### 5. Off unless a store is registered

A receiver without a store rejects a reference as `ClaimCheckNotConfigured`; it never hands an empty payload to a handler. A destination read by another system is excluded by name, and an oversized payload for it fails at the sender.

## Consequences

- New public API: `IClaimCheckStore`, `ClaimCheckOptions`, `SinewMessagingBuilder.UseClaimCheck` and `MaxPayloadBytes`, four `RejectReason` constants, and the package `Sinew.ClaimCheck.AzureBlob`.
- Contracts that are not encrypted are stored in clear for as long as the lifecycle rule allows.
- A receiver of an earlier version rejects a message with a reference, because the payload is empty. Deploy the store to the receivers before the senders.

## Related

- [Claim check guide](/guide/durability/claim-check)
- [M6: Message-body encryption](/adr/M6-message-encryption)
- [M18: Outbox quarantine](/adr/M18-outbox-quarantine)
