using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;

namespace Sinew.Messaging;

/// <summary>
/// Reads keys from a configuration section: <c>CurrentKeyId</c> names the key for new messages and <c>Keys:{id}</c> holds each
/// key as 32 bytes in base64. Any configuration source works (environment variables, user secrets, the Azure Key Vault
/// configuration provider), and a reload is seen on the next message, so a rotation does not need a restart.
/// </summary>
/// <remarks>
/// Key custody stays with whatever feeds the configuration. Configuration is readable by anything that can read the process's
/// environment or settings, so this provider is only as safe as that source. A key ID must be a valid configuration key
/// segment, which <see cref="MessageKey.IsValidId"/> already guarantees (no <c>:</c>).
/// </remarks>
public sealed class ConfigurationMessageKeyProvider : IMessageKeyProvider
{
    private readonly IConfiguration _section;

    // Parsing base64 per message would be wasted work; the raw text is kept so a changed value is noticed.
    private readonly ConcurrentDictionary<string, (string Raw, MessageKey Key)> _parsed = new(StringComparer.Ordinal);

    /// <summary>Creates a provider over a section.</summary>
    /// <param name="section">The section that holds <c>CurrentKeyId</c> and <c>Keys</c>, for example <c>configuration.GetSection("Sinew:Encryption")</c>.</param>
    public ConfigurationMessageKeyProvider(IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(section);
        _section = section;
    }

    /// <inheritdoc />
    public ValueTask<string> GetCurrentKeyIdAsync(ContractKey contract, string? tenant, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var id = _section["CurrentKeyId"];
        if (string.IsNullOrEmpty(id))
        {
            throw new InvalidOperationException("The encryption setting 'CurrentKeyId' is missing, so new messages have no key. Set it to the ID of one of the configured keys.");
        }

        if (!MessageKey.IsValidId(id) || Lookup(id) is null)
        {
            throw new InvalidOperationException(
                $"The encryption setting 'CurrentKeyId' names '{(MessageKey.IsValidId(id) ? id : "(invalid)")}', which has no value under 'Keys'. Add the key or change CurrentKeyId.");
        }

        return new ValueTask<string>(id);
    }

    /// <inheritdoc />
    public ValueTask<MessageKey?> GetKeyAsync(string keyId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(keyId);

        // A ':' would otherwise walk into a nested section instead of naming one key.
        return new ValueTask<MessageKey?>(MessageKey.IsValidId(keyId) ? Lookup(keyId) : null);
    }

    private MessageKey? Lookup(string keyId)
    {
        var raw = _section["Keys:" + keyId];
        if (string.IsNullOrEmpty(raw))
        {
            _parsed.TryRemove(keyId, out _);
            return null;
        }

        if (_parsed.TryGetValue(keyId, out var cached) && cached.Raw == raw)
        {
            return cached.Key;
        }

        var key = Parse(keyId, raw);
        _parsed[keyId] = (raw, key);
        return key;
    }

    private static MessageKey Parse(string keyId, string raw)
    {
        Span<byte> material = stackalloc byte[MessageKey.SizeInBytes + 1];
        try
        {
            if (!Convert.TryFromBase64String(raw, material, out var written) || written != MessageKey.SizeInBytes)
            {
                // The value is key material, so the message names the setting and never repeats the value.
                throw new InvalidOperationException(
                    string.Create(CultureInfo.InvariantCulture, $"The encryption key 'Keys:{keyId}' is not {MessageKey.SizeInBytes} bytes in base64. Generate 32 random bytes and encode them with base64."));
            }

            return new MessageKey(keyId, material[..written]);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(material);
        }
    }
}
