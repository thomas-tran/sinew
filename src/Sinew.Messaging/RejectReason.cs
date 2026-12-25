namespace Sinew.Messaging;

/// <summary>Reason codes for a message the receiver refuses. Every refusal carries one; nothing is dropped silently.</summary>
public static class RejectReason
{
    /// <summary>A required envelope attribute is missing or malformed, or the envelope version is unsupported.</summary>
    public const string InvalidEnvelope = "InvalidEnvelope";

    /// <summary>The wire name and version are not in the allowlist. The payload was not parsed.</summary>
    public const string UnknownContract = "UnknownContract";

    /// <summary>The contract has no codec for the declared content type.</summary>
    public const string UnsupportedContentType = "UnsupportedContentType";

    /// <summary>The payload is larger than the configured receive limit.</summary>
    public const string Oversize = "Oversize";

    /// <summary>The message passed its <c>expiresat</c> time.</summary>
    public const string Expired = "Expired";

    /// <summary>The payload could not be decoded as the contract.</summary>
    public const string DecodeFailed = "DecodeFailed";

    /// <summary>The message ID was seen before with a different payload.</summary>
    public const string IdConflict = "IdConflict";

    /// <summary>The handler failed on every allowed delivery attempt.</summary>
    public const string RetriesExhausted = "RetriesExhausted";

    /// <summary>The consumer has no handler for the decoded message type.</summary>
    public const string NoHandler = "NoHandler";

    /// <summary>The contract requires an encrypted payload and the message arrived in plaintext. Fails closed: a plaintext message is never accepted for a contract that promises encryption.</summary>
    public const string EncryptionRequired = "EncryptionRequired";

    /// <summary>The key ID in the envelope is not known to this service's key provider, or the service has no key provider. Not retried: the key must be added or the message quarantined.</summary>
    public const string UnknownKey = "UnknownKey";

    /// <summary>
    /// The payload failed authentication. Altered bytes, the wrong key, a ciphertext moved under another message ID, tenant or
    /// contract, and a payload too short to hold a nonce and tag all look the same on purpose, so the receiver is no oracle.
    /// </summary>
    public const string DecryptFailed = "DecryptFailed";

    /// <summary>
    /// The relay could not read the stored envelope of an outbox row and moved the row to the quarantine
    /// (<see cref="UnreadableRowPolicy.Quarantine"/>). The message was never sent.
    /// </summary>
    public const string UnreadableOutboxRow = "UnreadableOutboxRow";

    /// <summary>The message refers to a payload in a claim-check store, and the reference is malformed or the message also carries a payload.</summary>
    public const string InvalidClaimCheck = "InvalidClaimCheck";

    /// <summary>The message refers to a payload in a claim-check store, and this service has none (<see cref="SinewMessagingBuilder.UseClaimCheck"/>). Replay it once the store is configured.</summary>
    public const string ClaimCheckNotConfigured = "ClaimCheckNotConfigured";

    /// <summary>The claim-check store has no payload under the reference. It expired before the message was handled, or sender and receiver use different stores.</summary>
    public const string ClaimCheckMissing = "ClaimCheckMissing";

    /// <summary>The bytes in the claim-check store are not the ones the sender stored.</summary>
    public const string ClaimCheckMismatch = "ClaimCheckMismatch";
}
