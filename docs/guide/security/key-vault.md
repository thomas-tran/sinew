---
title: Key Vault key provider
description: Wrap message encryption keys with an Azure Key Vault key and unwrap them with a managed identity.
type: guide
area: security
verified: develop af13b92
---

# Key Vault key provider

`Sinew.Messaging.KeyVault` keeps the data keys for [message-body encryption](/guide/security/encryption) wrapped by an Azure Key Vault key. The message encryption itself does not change: it is still AES-256-GCM in `Sinew.Messaging`. What changes is custody. No one can read a plaintext data key from configuration, a backup or the outbox; the service gets it by asking Key Vault to unwrap it, as a Microsoft Entra ID identity, and each unwrap is an event in Key Vault's audit log.

::: info Status
Built and tested against a fake `CryptographyClient`. **Never run against a real Key Vault**: no emulator exists for it, so the real service's behaviour is unverified. The design has not had an independent cryptography review. The decisions, limits and open questions are in [ADR M9](/adr/M9-azure-key-vault-key-provider), which the product owner accepted on 2026-12-07.
:::

::: warning What this does and does not do
Key Vault holds the key that wraps your data keys. You own that key, who may use it, when it rotates and when it is destroyed. Sinew cannot certify that your system complies with PCI-DSS, HIPAA, GDPR or any other regime.
:::

## How it fits together

| Piece | Where it lives | Secret |
|---|---|---|
| Key Vault key (the key-encryption key) | Your vault. An RSA key that allows wrap and unwrap. | Never leaves Key Vault |
| Data key (a random 256-bit key) | In process memory while in use | Yes |
| Wrapped data key | Configuration, under `Keys:{id}` | **No.** It is ciphertext only Key Vault can open, so it can sit in appsettings or source control. |
| Key ID | In every encrypted envelope and in configuration | No |

A message carries a key ID. The provider finds the wrapped data key for that ID in configuration, asks Key Vault to unwrap it with the Key Vault key version that wrapped it, and keeps the result in memory for a short, fixed time.

## Set up Key Vault

You need one RSA key in a vault, and an identity for each service. These commands are an outline; they are not run by the repository's tests, so check them against the current Azure CLI documentation.

```bash
az keyvault key create --vault-name shop-kv --name shipping-messages --kty RSA --size 3072 --ops wrapKey unwrapKey
```

- Give every service that sends or reads encrypted messages permission to **unwrap** with that one key, through a managed identity (or AKS workload identity). Give **wrap** permission only to the identity that runs the step that creates wrapped keys.
- Do not give a service permission to read, export or manage the key.
- Turn on soft-delete and purge protection on the vault. Destroying the key makes the messages under it unreadable, and you want that to be a decision, not an accident.

## Register the provider

Name the Key Vault key **without a version**. Each wrapped data key records the version that wrapped it, so rotating the Key Vault key needs no change in the service.

<<< @/../tests/Sinew.Messaging.KeyVault.Tests/DocSamples/KeyVaultSamples.cs#register-key-vault{csharp}

The service signs in with `DefaultAzureCredential`: a managed identity in Azure, your developer sign-in locally. There is no overload that takes a connection string, a client secret or a credential. `ManagedIdentityClientId` selects a user-assigned identity. If `AZURE_CLIENT_SECRET` is set in the environment, `DefaultAzureCredential` may use it; keep it unset in production.

`UseKeyVaultKeyProvider` replaces `UseKeyProvider`; a service has one source of keys. The contract is marked `[Encrypted]` or registered with `encrypt: true` as on the [encryption page](/guide/security/encryption#turn-it-on).

## Create a key and start using it

A wrapped data key is made by `CreateWrappedKeyAsync`. It generates 256 random bits, has Key Vault wrap them with the current version of your key, clears the plaintext and returns text to store.

<<< @/../tests/Sinew.Messaging.KeyVault.Tests/DocSamples/KeyVaultSamples.cs#create-wrapped-key{csharp}

Put the result in configuration. The section has the same shape as the one `ConfigurationMessageKeyProvider` reads:

```json
{
  "Sinew": {
    "Encryption": {
      "CurrentKeyId": "shipping-2026-12",
      "Keys": {
        "shipping-2026-12": "sinew-kv1|RSA-OAEP-256|https://shop-kv.vault.azure.net/keys/shipping-messages/<version>|<base64 wrapped key>"
      }
    }
  }
}
```

A key ID is 1 to 64 characters from `A-Z a-z 0-9 . _ -`. The provider reads the section on every message, so a configuration reload takes effect without a restart. Removing a key from `Keys` makes its ID unknown at once, even while the key is cached.

## Rotate

There are two keys to rotate, and they are separate.

### Rotate a data key

The data key is what messages are encrypted with. Rotate it at the earliest of 90 days (or your policy), 2^30 messages across all producers, or suspected compromise. Sinew does not count messages for you.

1. Call `CreateWrappedKeyAsync` from a deployment step or an operator tool, as an identity that may wrap.
2. Add the result to `Keys` under a new ID on every service that reads the contract, and wait until each has reloaded its configuration or been redeployed.
3. Set `CurrentKeyId` to the new ID on the producers. It is read on every message, so the next message uses it.
4. Keep the old ID until no message under it is left: in the outbox, on the broker and in quarantine.
5. Remove the old ID from `Keys`. A message that still needs it is rejected as `UnknownKey`, and can be replayed once the key is added back.

This is the order from the [encryption page](/guide/security/encryption#rotate-keys): consumers get the new key first, then producers switch.

### Rotate the Key Vault key

The Key Vault key is what wraps data keys.

1. Create a new version of the key in Key Vault, by hand or with Key Vault's rotation policy. The service needs no change, because it names the key without a version.
2. Rotate a data key as above. Only data keys created after step 1 are wrapped by the new version; rotating the Key Vault key alone does not change which data key new messages use.
3. Keep the old version enabled until every data key it wrapped has been removed from `Keys` and no message under those data keys is left. There is no re-wrap operation yet. Disabling the version earlier makes those messages fail with `HTTP 403` from Key Vault; re-enabling it restores them.

## Revoke access

To revoke a service's access, remove its identity's unwrap permission on the Key Vault key, or disable the key version that wrapped its data keys.

The revocation lag equals the cache lifetime. A key unwrapped before the revocation stays in the process's cache and is used without a Key Vault call until `CacheLifetime` has passed since it was unwrapped: 15 minutes by default, at most 24 hours. The lifetime is absolute, so constant use does not extend it. Each instance has its own cache. Add the time Key Vault and Microsoft Entra ID take to apply the change; Sinew does not control or measure it.

To shorten the lag:

- Set `CacheLifetime` lower before you need it. It is read when the provider is created, so a change applies from the next start. A shorter lifetime means more Key Vault calls: about one per key per instance per lifetime.
- Restart the instances after revoking. The cache is held in memory only, so a restart empties it.
- To stop using one data key at once, remove its ID from `Keys` or replace its wrapped value, and reload configuration. The provider reads the section on every message and drops a cached key whose stored value changed. Messages under that key are then rejected as `UnknownKey`.

Revoking access does not protect a data key that has already left a process, for example in a process dump. If a data key may be exposed, rotate to a new one; messages encrypted under the old key stay readable to whoever holds it.

## When Key Vault is unavailable

The provider fails visibly. It never falls back to plaintext, to a guessed key, or to a key past its cache lifetime.

| Situation | What happens |
|---|---|
| Key Vault unreachable, slow (30 s default), or refuses the call | `KeyVaultKeyProviderException` that names the key ID and the HTTP status. A send fails and nothing is staged; a received message is redelivered by the transport. |
| The wrapped value in configuration was altered, or is not a valid value | The same exception. It is not reported as an unknown key. |
| The ID is not in configuration | The receiver rejects the message as `UnknownKey` (replayable once the key is added). No call to Key Vault. |
| The Key Vault key version that wrapped a data key is disabled or deleted | The same exception, with `HTTP 403` or `HTTP 404`. |
| `CurrentKeyId` missing or not in `Keys` | The exception, so staging fails. |

A key already in the cache keeps working during an outage until its lifetime ends. After that, messages that need it fail until Key Vault answers. A long outage under load makes one failing call per message that needs an uncached key; there is no circuit breaker.

## The cache

Unwrapped keys are held in memory so a message does not cost a Key Vault call.

| Option | Default | Allowed | Meaning |
|---|---|---|---|
| `CacheLifetime` | 15 minutes | more than 0, up to 24 hours | Absolute: a key in constant use still expires. This is how long a revoked permission or a disabled key can go unnoticed by a running service; see [Revoke access](#revoke-access). |
| `CacheCapacity` | 64 | 1 to 4096 | When full, the key cached longest ago is dropped. |
| `UnwrapTimeout` | 30 seconds | more than 0 | One unwrap call, shared by every caller waiting for that key. |
| `VerifyOnStartup` | on | | Fail host start unless the current key unwraps, so a wrong key URI or a missing permission shows at deployment. Set it to `false` for a service that must start while Key Vault is unavailable. |

Plaintext keys in the cache are not zeroed when dropped. A process dump of a running service contains them.

Check the current key without sending a message:

<<< @/../tests/Sinew.Messaging.KeyVault.Tests/DocSamples/KeyVaultSamples.cs#check-key-vault{csharp}

## Monitor

| Metric | Attributes | Meaning |
|---|---|---|
| `sinew.keyvault.calls` | `sinew.keyvault.operation` (`wrap`, `unwrap`), `sinew.keyvault.outcome` (`success`, `failure`) | Calls made to Key Vault |
| `sinew.keyvault.cache.hits` | none | Keys served without a call |

Alert on a rising `failure` count. Key Vault's own audit log shows each unwrap and which identity made it; with the cache that is about one per key per instance per cache lifetime, not one per message.

## Limits

- Not run against a real Key Vault. See the "Not verified" list in [ADR M9](/adr/M9-azure-key-vault-key-provider#what-was-verified).
- A wrapped value is not bound to the key ID it is stored under: someone who can write your configuration can put one valid wrapped key under another ID. Protect who can write the `Sinew:Encryption` section.
- `DefaultAzureCredential` only. Sovereign clouds and a custom authority host are not configurable.
- RSA-OAEP-256 only. Managed HSM symmetric keys (AES key wrap) and EC keys are not supported.
- Per-tenant keys: the tenant is passed to the provider and ignored; one current key serves all tenants.

## Not built

- Re-wrapping data keys under a newer Key Vault key version.
- Automatic creation of data keys; a key catalog stored in Key Vault, Storage or a database instead of configuration.
- A circuit breaker and a duration metric for Key Vault calls.

## Related

- [Message-body encryption](/guide/security/encryption)
- [ADR M9: Azure Key Vault key provider](/adr/M9-azure-key-vault-key-provider)
- [ADR M6: message-body encryption](/adr/M6-message-encryption)
- [Azure](/guide/cloud/azure)
