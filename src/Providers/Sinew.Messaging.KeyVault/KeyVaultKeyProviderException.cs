using System;

namespace Sinew.Messaging.KeyVault;

/// <summary>
/// A key could not be provided: Key Vault was unreachable or refused the call, a wrapped key was malformed or did not unwrap, or the
/// provider's configuration is incomplete. It is thrown, never turned into "no key" and never into plaintext, so the send fails or
/// the message is redelivered. The message names the key ID and the cause; it never contains key material.
/// </summary>
public sealed class KeyVaultKeyProviderException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What happened, why, and what to do.</param>
    /// <param name="innerException">The cause, such as the Key Vault client's exception, or <see langword="null"/>.</param>
    public KeyVaultKeyProviderException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
