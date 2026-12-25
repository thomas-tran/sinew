---
title: "M6: Message-body encryption"
description: Decision on AES-256-GCM message-body encryption, the key-provider interface and the threat model.
type: design
area: security
verified: 0e051d9
---

# M6: Message-body encryption

::: info Status
Built. Tested on .NET 10 and .NET 11. Verified against: unit and property tests and PostgreSQL 17.6, including a search of stored bytes. Not verified: an independent cryptography review, FIPS mode, any remote key service. Not built: AWS KMS and Google Cloud KMS providers, field-level encryption, crypto-shredding, redaction of `[PersonalData]` properties.
:::

**Status:** Accepted by the product owner on 2026-12-06; implemented. Amended 2026-12-10: scheme version 2 binds the expiry (decision 5). Amended 2026-12-23 by the implementer, not yet reviewed by the owner: `[Encrypted]`, `[PersonalData]` and SNW0601 (decision 6). No dedicated cryptography review; the outside security review of 2026-12-10 covered it · **Roadmap:** 2.3 · **Scope:** the envelope, the serializer, the key-provider interface, and the minimum in the stager and consumer

## Context

Some compliance regimes (PCI-DSS, HIPAA, GDPR) ask for protection of personal or cardholder data at rest above what a broker or a database offers. Disk encryption in the broker and the database protects a stolen disk. It does not protect against someone who can read the outbox table, a broker's message browser, a backup, a dead-letter queue or a quarantine listing. Encrypting the message body in Sinew means those places hold ciphertext.

Sinew supplies the control. It does not certify compliance, and it does not hold keys: key custody, access policy, rotation schedule and destruction stay with the operator, behind `IMessageKeyProvider`. The docs say this in the same words.

## Invariants

1. **No plaintext body outside the process that produced or consumed it.** An encrypted contract's payload is ciphertext in the outbox row, on the broker, in the inbox record and in logs. Plaintext exists only inside the serializer call that encodes or decodes it.
2. **A ciphertext belongs to one message.** Moving it under another message ID, tenant, contract or key fails authentication.
3. **Fail closed.** A message for a contract that promises encryption is never accepted in plaintext. An unknown key, an unknown algorithm or an altered payload is refused with a reason code; nothing is parsed before it authenticates.
4. **No secret in any diagnostic.** Exceptions, log lines, reason details and `ToString` output name the message ID, the contract and the key ID. They never contain payload content or key material.
5. **A nonce is never reused under one key** to the degree that random 96-bit nonces allow (analysis below), and the operator rotates before the bound is reached.

## Threat model

| Asset | Adversary | In scope |
|---|---|---|
| Message body at rest in the outbox, inbox, broker, backups, dead-letter and quarantine stores | Reads storage without the key: DBA, backup operator, broker operator, someone with a stolen backup or a SQL injection that reads tables | Yes. Confidentiality of the body. |
| Integrity of the body in transit and at rest | Can write to the broker or the table: alters bytes, replays a captured message, moves a ciphertext under another envelope, strips encryption so plaintext is accepted | Yes. AES-GCM authenticates the body; the associated data binds it to the envelope identity; the receiver's contract decides whether plaintext is acceptable. |
| Key material | Reads logs, traces, exceptions, process dumps of other services | Partly. Sinew never prints a key. A process dump of the service itself contains keys; that is out of scope. |
| Envelope headers (routing) | Same readers as above | **No.** Headers stay readable so brokers can route, partition and filter. See the table below. |
| Availability | Deletes messages, floods the broker, takes the key service down | No, except that a provider outage redelivers instead of rejecting. |
| Compromised producer or consumer with legitimate key access | Reads or forges messages with the key | No. Encryption does not separate services that share a key. Use separate keys per contract or per tenant through the provider. |
| Traffic analysis | Observes sizes, timing and counts | No. Ciphertext length is plaintext length plus 28 bytes. |

What is and is not protected:

| Protected | Readable by anyone who can read the row or the message |
|---|---|
| The payload bytes (the encoded message body) | Message ID, source, contract name and version, time, subject or topic, correlation and causation IDs, tenant, ordering key, expiry, origin subject, propagated headers, key ID, encryption algorithm and scheme version, payload size |

Consequences the owner of a contract has to accept: a tenant ID, an ordering key or a propagated header that holds personal data is **not** encrypted. The outbox row's `tenant`, `message_type` and `ordering_key` columns are plaintext. Put identifiers there, not names or card numbers. Headers other than message ID, contract, tenant, the encryption attributes and, from scheme version 2, the expiry are not in the associated data, so an attacker who can write to the broker can change `orderingkey` without breaking authentication; protect the broker's write path with its own access control. Scheme version 1 left the expiry out too, so such an attacker could change or remove `expiresat`; version 2 binds it (decision B in the [threat model](https://github.com/thomas-tran/sinew/blob/develop/docs/engineering/threat-model.md#decisions-for-10)).

## Decisions

### 1. What is encrypted: the payload only, inside the envelope

| # | Option | Verdict |
|---|---|---|
| A | Rely on broker and database encryption at rest | Does not meet the requirement the feature exists for. Kept as the baseline for everything that is not marked encrypted. |
| B | **Encrypt the payload bytes; leave envelope attributes readable** | **Chosen.** Routing, ordering, tenancy, dedupe and the relay work without the key. |
| C | Encrypt payload and headers (wrap the whole message) | Brokers can no longer route, partition or filter; the relay and the consumer would need the key before they could read the contract name. Rejected. |
| D | Encrypt chosen properties (field-level) | Needs per-property metadata in the generator and a format for partial payloads. A valid later feature; not needed to meet the requirement. Not built. |

### 2. Cipher: AES-256-GCM from the platform

`System.Security.Cryptography.AesGcm`, 256-bit key, 96-bit nonce, 128-bit tag. No custom primitive and no third-party crypto package. The platform's implementation is the one the operating system provides (CNG on Windows, OpenSSL on Linux), which is what an auditor can reason about. ChaCha20-Poly1305 is also in the platform and would be the choice without hardware AES; AES-GCM is the one named in the compliance guidance this feature answers to. The algorithm is carried in the envelope (`A256GCM`) so another can be added without a format change.

### 3. Nonce: 96 random bits per message from `RandomNumberGenerator`

| # | Option | Verdict |
|---|---|---|
| A | **Random 96-bit nonce per message** | **Chosen.** Stateless: any number of producer instances share a key with no coordination. |
| B | Counter nonce | Needs a durable, exclusive counter per key across all producer instances. A restored backup or a second instance reuses nonces. Rejected. |
| C | Per-message subkey from HKDF over a random salt, fixed nonce | Removes the volume limit, but it is a construction of our own on top of the primitives, which the 1.0 plan says not to do before an independent review. Revisit after review. |

**Collision analysis.** For `n` messages encrypted under one key, the probability that any two share a nonce is about `n² / 2^97` (birthday bound, 96-bit nonce).

| Messages under one key | Probability of any nonce repeat |
|---|---|
| 1,000,000 (10^6) | about 6 x 10^-18 |
| 1,000,000,000 (10^9) | about 6 x 10^-12 |
| 2^30 (about 1.07 x 10^9) | about 2^-37 (7 x 10^-12) |
| 2^32 (about 4.3 x 10^9), the NIST SP 800-38D limit for random nonces | about 2^-33 (1.2 x 10^-10) |

A repeat is not a graceful failure. Two messages under one key and nonce reveal the XOR of their plaintexts and let an attacker recover the authentication subkey and forge messages. That is why the limit below is a rotation rule and not a suggestion.

**Rotation policy (data-encryption key).** The operator rotates a key at the earlier of:

- 90 days, or the period the operator's own policy sets;
- 2^30 messages encrypted under it, counted across all producer instances;
- any suspicion that a service holding it was compromised.

2^32 messages is a hard ceiling that no setting should approach. Sinew does not count messages across processes, so it cannot enforce the volume limit; the operator counts by key ID (the key ID is readable in the envelope, and a per-key counter metric is listed under "Not built"). Rotation order: add the new key to every consumer's provider first, then change the current key ID on producers, then keep the old key until every message under it has been consumed, expired or replayed and the quarantine retention has passed.

Platform behaviour is verified by tests, not assumed: 2^18 nonces from the real generator are unique (`Nonces_are_unique_over_a_large_sample`). That sample cannot show the generator is good; it catches a broken wiring such as a zeroed or constant nonce.

### 4. Keys: a key ID names a data-encryption key held by the provider

| # | Option | Verdict |
|---|---|---|
| A | **Direct model: the envelope carries a key ID; the provider resolves the ID to a 256-bit key** | **Chosen.** Smallest public surface, and the provider can implement any custody model behind it: a vault that returns the key, a KMS that unwraps a stored wrapped key, configuration. |
| B | Envelope model in the library: a data key per message or per period, wrapped by a key-encryption key (KEK), the wrapped key stored in every message | The pattern the earlier design page described. It puts a wrapped key of 300 to 600 bytes in every message and a wrap or unwrap call policy into the library. A provider can still do this behind option A: its key ID can name a wrapped key. Not built in the library. |
| C | Wrap keys with ASP.NET `IDataProtection` | Ties `Sinew.Messaging` to an ASP.NET package; the data-protection key ring has its own expiry and rotation rules and is intended for short-lived application data. Possible as a user-written provider. Not built. |

Interface (both methods async so a Key Vault or KMS provider can call a remote service; retired keys keep resolving):

- `GetCurrentKeyIdAsync(contract, tenant, ct)` returns the ID for new messages. The tenant argument lets a provider choose a key per tenant; the built providers ignore it.
- `GetKeyAsync(keyId, ct)` returns the key or `null` when the provider does not know the ID. A provider that is down throws; that is a transient failure, not an unknown key.

Built providers: `StaticMessageKeyProvider` (fixed set in memory: tests, development, keys loaded once from a source the operator controls) and `ConfigurationMessageKeyProvider` (`CurrentKeyId` and `Keys:{id}` in base64 from any configuration source, re-read on every call so a configuration reload rotates without a restart). A configuration provider is exactly as safe as the source that feeds it; the Azure Key Vault configuration provider is one way to feed it. The dedicated Key Vault provider belongs to the Azure tier and needs nothing beyond this interface.

A key ID is 1 to 64 characters from `A-Z a-z 0-9 . _ -`. The receiver validates the ID from the wire before it reaches a provider, so a hostile header cannot inject text into a vault URL, a log line or a configuration path.

### 5. Associated data: identity of the envelope

The tag covers, in this order: a fixed magic string, key ID, algorithm, scheme version, **message ID as UTF-8 text**, contract name, contract version, and tenant (a presence flag, then the tenant). From scheme version 2 the expiry follows: a presence flag, then the expiry in UTC ticks (8 bytes, big endian). Every variable-length field is length-prefixed (4 bytes, big endian), so characters cannot be moved from one field to the next. The layouts are pinned by tests (`Build_matches_the_documented_layout`, `Build_for_version_2_appends_an_expiry_flag_and_the_expiry_in_utc_ticks`).

Amendment, 2026-12-10. Version 1 did not bind the expiry, and the inbox retention window relies on the expiry to refuse an old message sent again, so an outside review asked for it. Version 2 binds it; the owner chose to do so before 1.0 because a later change would need a scheme version and a coordinated upgrade of a released fleet. Senders write version 2 and receivers read 1 and 2. The scheme version is bound, so a version 2 message relabelled as version 1 fails authentication. A build that reads only version 1 refuses version 2, so receivers are upgraded first.

The message ID is bound as text, not as the 16 bytes of a GUID, so an ID that is not a UUID binds the same way. The text is the canonical lowercase hyphenated form for the current GUID IDs. A message ID, correlation ID or tenant that changes representation between producer and consumer would fail authentication; that is the intended outcome for an ID that was altered and an argument to keep IDs canonical for an ID that was merely reformatted.

Not bound: the other envelope attributes (see the threat model), and the content type, which brokers and adapters may re-case.

### 6. Opt-in per contract

`AddContract<T>(typeInfo, destination, orderingKey, encrypt: true)` or `ContractRegistryBuilder.Add(..., encrypt: true)`. The flag is part of the receiver's contract too: a contract marked encrypted refuses plaintext (`EncryptionRequired`), so an attacker who strips the encryption attributes cannot downgrade a message. A contract that is not marked encrypted still decrypts an encrypted message when a key provider is configured, so a producer can turn encryption on before every consumer has been redeployed with the flag; with no provider it refuses (`UnknownKey`). A service with any encrypted contract and no key provider fails at registration, not at the first message.

Amendment, 2026-12-23. The first version left an attribute on the message type for the analyzer item. It is built now, with the analyzer, because neither is of use alone: SNW0601 needs something on the type to look for, since it cannot see a registration in another project, and the attribute without the rule is easy to forget.

- `[Encrypted]` and `[PersonalData]` are in `Sinew.Abstractions`, so a contracts project that references nothing else can use them.
- `[Encrypted]` has the effect of `encrypt: true`. It is read once from the statically known type when the contract entry is built, which every registration path goes through. No message is inspected at run time.
- The attribute wins over the registration. `encrypt: false` is the default value of the parameter, so it cannot be told apart from an argument that was not given; if it switched the attribute off, every ordinary registration would. To send the contract in plaintext, remove the attribute.
- `[Encrypted]` is inherited, because a derived message carries the properties that made its base type sensitive.
- `[PersonalData]` is a label for a property. It redacts, masks and encrypts nothing, and its documentation says so. SNW0601 is a warning and not an error, because a service may encrypt with `encrypt: true`, which the rule does not see.
- The generator does not read either attribute. The earlier design had it feed a manifest fragment that is not built.

### 7. Payload hash: ciphertext

`PayloadHash` is XxHash128 over "the payload exactly as stored and sent". It stays that: for an encrypted message it hashes the ciphertext.

| Hash over | Effect |
|---|---|
| Plaintext | The hash is stored in the outbox row and the inbox record in the clear. XxHash128 is unkeyed and non-cryptographic, so anyone who can read those tables can test a guess of a low-entropy body (a status code, a short name) by hashing it. That puts a plaintext oracle next to the ciphertext and defeats part of the purpose. |
| **Ciphertext** (chosen) | The random nonce makes the hash unrelated to the body. No leak. |

The cost: duplicate detection compares ciphertext. A redelivery of the stored bytes has the same hash, so it is a duplicate, as before. A producer that encrypts the same message twice under one message ID produces two different ciphertexts, and the consumer reports `IdConflict` for the second. The outbox avoids this because a message is encoded and encrypted once at staging and the stored bytes are resent. A producer that bypasses the outbox and re-serializes under a fixed ID must reuse the first `SerializedMessage`. The test `The_same_message_id_encrypted_twice_is_an_IdConflict_because_the_ciphertext_differs` records this.

### 8. Wire format

Additive extension attributes: `sinewencalg`, `sinewenckeyid`, `sinewencver` (as `ce_`-prefixed headers in the CloudEvents binding). All three are present or none is. Plaintext envelopes are byte-for-byte what they were: format version 1, existing golden file unchanged.

An encrypted envelope declares **format version 2** (`EnvelopeFormat.EncryptedVersion`). A reader that predates encryption reads only version 1 and refuses a version 2 envelope as unsupported, instead of treating ciphertext as the payload and failing later with a decode error. A reader that knows version 2 requires version 2 whenever the encryption attributes are present. A new golden file (`envelope-v2-encrypted.json`) pins the encrypted form.

Payload layout, scheme versions 1 and 2 (they differ only in the associated data): `nonce (12 bytes) || ciphertext || tag (16 bytes)`. Overhead 28 bytes, which counts against the transport's size limit.

The encryption layer uses the envelope attribute names and the in-memory `PayloadEncryption` value, not the CloudEvents header names. A different wire profile maps the same three values; the associated data does not depend on how they travel.

### 9. Receive side

Order: payload size, contract allowlist, content type, expiry, key lookup, authentication, decode. A key is not requested for a message that is refused for size, contract or expiry, and nothing is parsed before it authenticates.

| Condition | Result | Retried |
|---|---|---|
| Contract is encrypted and the message is plaintext | Reject `EncryptionRequired` | No |
| Encryption attributes partial, unknown algorithm, unknown scheme version, invalid key ID, or encrypted under format version 1 | Reject `InvalidEnvelope` | No |
| Key ID unknown to the provider, or no provider | Reject `UnknownKey` | No. Add the key and replay from quarantine. |
| Payload altered, wrong key, ciphertext moved under another ID, tenant or contract, payload shorter than 28 bytes | Reject `DecryptFailed`. All of these are one outcome on purpose, so the receiver is not an oracle for which part was wrong. | No |
| Authentic payload that is not a valid contract body | Reject `DecodeFailed` | No |
| Key provider throws (outage, timeout, throttling) | The exception propagates; the transport redelivers | Yes, by the transport. A provider that stays down is bounded only by the consumer's delivery limit and the error policy of roadmap 0.3. |

Reason details name the message ID and, for `UnknownKey`, the key ID. They never contain payload content or key material (tested with a capturing logger across success, tamper, unknown key and wrong key). A handler that throws is logged with its exception by the consumer as before; the handler's own exception text is the handler author's responsibility.

## Consequences

- Every encrypted message is 28 bytes larger.
- Encrypted payloads cannot be filtered by content on the broker.
- `MessageSerializer.Serialize` throws for an encrypted contract and points to `SerializeAsync`; `Deserialize` refuses an encrypted message without throwing and points to `DeserializeAsync`. The stager and the consumer call the asynchronous overloads.
- Replay, redrive and quarantine inspection need the key. Keep retired keys resolvable for the retention horizon.
- Destroying a key makes every message under it unreadable, wherever copies exist. That is the crypto-shredding lever; the workflow around it is not built.
- Decrypted plaintext exists transiently in managed memory (the encode buffer, the decrypted buffer, the decoded object). The buffers Sinew allocates for the encrypted path are cleared after use; the decoded message and the codec's own buffers are not, and the garbage collector may leave copies. A process dump of a running service contains plaintext and keys.

## Not built

- Azure Key Vault, AWS KMS and Google Cloud KMS providers (Azure tier and later); per-tenant key catalog; DEK and KEK wrapping in the library; crypto-shredding workflow.
- Redaction or masking driven by `[PersonalData]`.
- Encryption of claim-check blobs (built since: ADR M19 stores the ciphertext of an encrypted contract).
- A per-key counter metric to support the 2^30 rotation rule. It touches `MessagingTelemetry`, which the consumer-host work is changing; it follows that merge.
- Field-level encryption.

## What was verified

On Windows 11 with the .NET 10 and .NET 11 SDKs, 2026-12-06:

- Unit, property (CsCheck, fixed seed) and in-memory end-to-end tests for round trip, tamper (every bit of a sample payload, nonce, tag, key ID, message ID, tenant, contract), wrong key, unknown key, rotation, plaintext downgrade, replay under another ID, provider outage, nonce uniqueness over 2^18 draws, log content, and golden files for the plaintext and encrypted envelope.
- PostgreSQL 17.6 in Docker (Testcontainers): the stored outbox row, the relay's bytes and the inbox record searched as raw bytes for the plaintext.

On Windows 11 with SDKs 10.0.116 and 11.0.101, 2026-12-23, for `[Encrypted]`: `EncryptedAttributeTests` sends and receives through each registration path (the builder, the registry with JSON metadata and with a codec, `encrypt: false` given, `inboundOnly`), for a class, a struct and a derived type, and starts a service with no key provider.

Not verified: a review of the design and the code by a cryptographer (the 1.0 plan asked for one before M3 closed; the owner accepted the general outside security review of 2026-12-10 for gate 3 instead); behaviour under FIPS-mode platform crypto; behaviour with a remote key service (only in-memory and configuration providers exist); throughput and latency (no benchmark was run).
