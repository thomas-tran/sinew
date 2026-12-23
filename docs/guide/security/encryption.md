---
title: Message-body encryption
description: Encrypt message payloads with AES-256-GCM before they reach the outbox, and rotate keys.
type: guide
area: security
verified: develop 7e4c371
---

# Message-body encryption

Marking a message type `[Encrypted]`, or registering its contract with `encrypt: true`, encrypts its payload with AES-256-GCM before the message is written to the outbox, so the body is ciphertext in the database, on the broker and in the inbox record. The envelope headers stay readable so brokers can route and the relay can order.

::: info Status
Built and tested, in memory and on PostgreSQL. `[Encrypted]`, `[PersonalData]` and analyzer SNW0601 are in the source and not yet in a release (1.0.0 has `encrypt: true` only); tested on 2026-12-23. The reasoning, the threat model and the options that were rejected are in [ADR M6](/adr/M6-message-encryption). The design has not had an independent cryptography review. Anything under [Not built](#not-built) does not exist yet.
:::

::: warning What this does and does not do
Sinew supplies a control that compliance regimes such as PCI-DSS, HIPAA and GDPR ask for: the message body is encrypted at rest above what the broker or the database provides. Sinew cannot certify that your system complies with any of them. Where the keys live, who may read them, how often they rotate and when they are destroyed is your decision and your responsibility; Sinew only asks your key provider for a key. Payment card data still does not belong in a message: send the payment provider's token.
:::

## What is protected

| Encrypted | Readable by anyone who can read the outbox row or the message |
|---|---|
| The payload (the encoded message body) | Message ID, source, contract name and version, time, subject or topic, correlation and causation IDs, **tenant**, **ordering key**, expiry, origin subject, propagated headers, the key ID, the payload size |

Put identifiers in the tenant, the ordering key and propagated headers, never names or card numbers: those are not encrypted. The ciphertext is 28 bytes longer than the plaintext, so the size of a message is visible.

## Turn it on

Mark the message type with `[Encrypted]`:

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/EncryptionSamples.cs#encrypted-contract{csharp}

Register the contract as usual and give messaging a key provider:

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/EncryptionSamples.cs#register-encryption{csharp}

The attribute is read once, when the contract is registered. It holds on every registration: `encrypt: false`, a contract registered with `inboundOnly: true` and a contract with your own codec are encrypted too. A type that inherits from an `[Encrypted]` type is encrypted as well, because it carries the same properties.

When you cannot mark the type, because it comes from another team's package, pass `encrypt: true` instead. The effect is the same, but every service that registers the contract has to pass it:

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/EncryptionSamples.cs#encrypt-at-registration{csharp}

`AddSinewMessaging` throws if a contract is encrypted and there is no key provider, so a missing key source fails at startup, not on the first message. On the receiving side an encrypted contract means that the receiver refuses a plaintext message for it. A receiving service whose contract is not encrypted still decrypts an encrypted message when it has a key provider, so you can switch producers before every consumer is redeployed.

Call `MessageSerializer.SerializeAsync` and `DeserializeAsync` when you use the serializer directly: the key provider is asynchronous. `Serialize` throws for an encrypted contract and `Deserialize` refuses an encrypted message; both say so in their message.

### Turn it on for a contract already in use

A receiver that knows the contract as encrypted refuses the plaintext messages that are still on their way to it. Go in this order:

1. Give every consumer a key provider that knows the key. The contract does not change yet.
2. Mark the type, or pass `encrypt: true`, and deploy the producers.
3. When the outbox, the broker and the scheduled messages hold no plaintext message of the contract, deploy the consumers with the change. A plaintext message left in quarantine is refused if you replay it after that.

When the type is in a package that producers and consumers share, a consumer takes `[Encrypted]` with the package update, so hold the update back on the consumers until step 3. A service that takes the update without a key provider does not start.

## Mark personal data

`[PersonalData]` on a property says that it holds personal data. It is only a label. Sinew does not redact, mask or encrypt the property because of it, and logs, traces and quarantine listings treat it like any other property. `[Encrypted]` is what protects the data.

The label is read by [analyzer SNW0601](/reference/analyzers#snw0601). It warns when a message that leaves the process, one with `[Message]` or an `IIntegrationEvent`, has a `[PersonalData]` property and is not `[Encrypted]`. The property may be on the message, on a base type or on a type the message holds. Its code fix adds `[Encrypted]`.

- The rule does not see `encrypt: true`, because the registration can be in another project. Mark the type as well.
- `[Encrypted]` covers the payload only. A `[PersonalData]` property that is also the `[BusinessKey]`, or that you use as the tenant or the ordering key, is copied into the envelope and stays readable. No rule checks this.
- ASP.NET Core Identity has a `PersonalDataAttribute` too, which Sinew ignores. In a file that imports both namespaces, write `[property: Sinew.PersonalData]` or add `using PersonalData = Sinew.PersonalDataAttribute;`.

## Key providers

A key provider turns a key ID into a 256-bit key. Sinew never stores, generates or rotates keys for you.

| Provider | Use for | Notes |
|---|---|---|
| `StaticMessageKeyProvider` | Tests, development, keys loaded once at startup from a source you control | A fixed set held in memory. One current key and any number of retired keys. Rotating means a new process. |
| `ConfigurationMessageKeyProvider` | Keys supplied through configuration: environment variables, user secrets, the Azure Key Vault configuration provider | Reads `CurrentKeyId` and `Keys:{id}` (32 bytes, base64) on every call, so a configuration reload rotates without a restart. Only as safe as the configuration source: anything that can read the process's settings can read the keys. |
| `KeyVaultMessageKeyProvider` (package `Sinew.Messaging.KeyVault`) | Data keys wrapped by an Azure Key Vault key, unwrapped with a managed identity | Wrapped keys sit in configuration (they are ciphertext); unwrapped keys are cached for a bounded time; Key Vault trouble fails the send or redelivers the message. Never run against a real vault. See [Key Vault key provider](/guide/security/key-vault). |
| Your own `IMessageKeyProvider` | A vault, a KMS or an HSM | Two async methods: the current key ID for a contract and tenant, and a key by ID. Return `null` for an ID you do not know; throw for an outage. |

```json
{
  "Sinew": {
    "Encryption": {
      "CurrentKeyId": "2026-12",
      "Keys": {
        "2026-06": "base64 of 32 random bytes",
        "2026-12": "base64 of 32 random bytes"
      }
    }
  }
}
```

A key ID is 1 to 64 characters from `A-Z a-z 0-9 . _ -`. Generate keys from a cryptographic random source (`RandomNumberGenerator.GetBytes(32)`); a passphrase is not a key. The key ID is carried in every encrypted envelope and is not secret.

## Rotate keys

New messages use the key the provider names as current. Old messages carry the ID of the key they were encrypted with, so old keys must keep resolving until nothing encrypted with them is left (outbox, broker retention, quarantine, replay).

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/EncryptionSamples.cs#rotate-keys{csharp}

Order of a rotation: add the new key to every consumer, then make it current on producers, then retire the old key after its messages are gone. Removing a key that messages still need makes those messages unreadable: they are rejected as `UnknownKey`.

Rotate each key at the earliest of 90 days (or your own policy), 2^30 messages across all producers, or any suspicion of compromise. The volume limit exists because every message uses a random 96-bit nonce under the key; two messages with the same nonce under one key break the confidentiality and the integrity of both. At 2^30 messages the chance of any repeat is about 7 in 10^12; the figures and the 2^32 ceiling are in [ADR M6](/adr/M6-message-encryption). Sinew does not count messages across processes, so you have to: the key ID is readable in each envelope.

## What a receiver does with a bad message

| Situation | Result | Retried |
|---|---|---|
| Contract is encrypted, message is plaintext | Rejected: `EncryptionRequired` | No |
| Key ID not known to the provider, or no provider | Rejected: `UnknownKey` | No. Add the key, then replay from quarantine. |
| Payload altered, wrong key, ciphertext moved under another message ID, tenant or contract | Rejected: `DecryptFailed`. These are one outcome on purpose. | No |
| Encryption attributes malformed or unsupported | Rejected: `InvalidEnvelope` | No |
| The key provider fails (timeout, outage) | Not rejected. The exception goes to the transport, which redelivers. | Yes |

The ciphertext is bound to the message ID, contract name and version, tenant, key ID, algorithm, scheme version and expiry (`expiresat`). A captured ciphertext cannot be attached to another message, a message cannot be sent again as a different one, and changing or removing its expiry makes the receiver refuse it as `DecryptFailed`. The expiry is what refuses an old message sent again after the inbox retention window. The other headers are not authenticated: whoever can rewrite broker headers can change the ordering key or subject. Protect who can write to the broker.

The expiry is bound from scheme version 2, which `1.0.0-rc.2` writes. A receiver reads versions 1 and 2, so messages staged by an earlier build are still read, with their expiry unbound. A build before `1.0.0-rc.2` reads only version 1 and refuses version 2 as `InvalidEnvelope`: upgrade the services that receive an encrypted contract before the services that send it. See decision B in the [threat model](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/threat-model.md#decisions-for-10).

Reject details name the message ID and, for `UnknownKey`, the key ID. They never contain payload content or key material. A handler that throws is logged with its exception, as before: do not put personal data in your own exception messages.

## Duplicates and the payload hash

Duplicate detection hashes the stored bytes, which for an encrypted message are the ciphertext. A redelivery of the same bytes is a duplicate. If a producer encrypts the same message twice under one message ID, the two ciphertexts differ and the consumer reports `IdConflict` for the second. The outbox encrypts once, at staging, and resends the stored bytes, so this does not happen through it. The hash is taken over ciphertext on purpose: a hash of the plaintext would sit in the database next to the ciphertext and let anyone with read access test guesses of a short body.

## Limits

- Encrypted payloads cannot be filtered by content on the broker. Filter on headers or topics.
- Replay, redrive and quarantine inspection need the key.
- A key provider outage stops staging encrypted messages (nothing is staged) and makes consumers redeliver. How long a persistent outage is retried is bounded only by the consumer's delivery limit.
- The service's own memory holds plaintext and keys while it works. A process dump contains them. Sinew clears the buffers it allocates for encryption; the decoded message and the codec's buffers are not cleared.
- Encryption does not separate services that share a key. Use a different key per contract or per tenant if a compromise of one service must not expose another's messages.
- Platform crypto: `AesGcm` uses the operating system's implementation. Whether that meets a FIPS requirement depends on the platform and its configuration; Sinew makes no claim.

## Test it

Search raw bytes, not what the library returns:

<<< @/../tests/Sinew.Messaging.Tests/DocSamples/EncryptionSamples.cs#assert-no-plaintext{csharp}

The repository's tests do this against the stored outbox row, the bytes the relay sends and the inbox record on PostgreSQL. Use `StaticMessageKeyProvider` in tests.

## Not built

None of these is in `src/` or in the public API.

- Key providers for AWS KMS and Google Cloud KMS. The Azure Key Vault provider is built (see [Key Vault key provider](/guide/security/key-vault)); it needed no change to `IMessageKeyProvider`.
- Per-tenant keys from the tenant catalog. A provider can already choose a key by tenant, since the tenant is passed to `GetCurrentKeyIdAsync`.
- A crypto-shredding workflow: destroying a key makes every message encrypted under it unreadable, which works today; the offboarding steps around it are not built.
- Redaction or masking of `[PersonalData]` properties in logs, traces or quarantine listings.
- Encryption of claim-check blobs (claim check itself is not built).
- A per-key message counter metric, to support the rotation rule above.
- Field-level encryption.

## Related

- [ADR M6: message-body encryption](/adr/M6-message-encryption)
- [Key Vault key provider](/guide/security/key-vault) and [ADR M9](/adr/M9-azure-key-vault-key-provider)
- [Claim check](/guide/durability/claim-check)
- [Multi-tenancy](/guide/multi-tenancy)
- [Observability](/guide/observability)
- [Security design](/design/security) and the [threat model](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/threat-model.md)
