using System;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Security.KeyVault.Keys.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging.KeyVault;

/// <summary>
/// Supplies message-encryption keys that are wrapped by an Azure Key Vault key. Each data key is 256 random bits that exist in
/// plaintext only in memory; at rest it is a wrapped value (see <see cref="CreateWrappedKeyAsync"/>) kept in configuration under
/// <c>Keys:{id}</c>, with <c>CurrentKeyId</c> naming the key for new messages. Unwrapping needs permission on the Key Vault key, and
/// every unwrap is a Key Vault audit event. Unwrapped keys are cached for a bounded time.
/// </summary>
/// <remarks>
/// The provider authenticates with <c>DefaultAzureCredential</c> (managed identity in Azure) and accepts no secret. It never returns
/// a key it could not unwrap, never returns plaintext or a guessed key, and throws <see cref="KeyVaultKeyProviderException"/> when
/// Key Vault is unreachable or refuses, so a send fails and a received message is redelivered. It returns <see langword="null"/>
/// only for an ID the catalog does not contain. It has not had an independent cryptography review and has not been run against a
/// real vault; see ADR M9.
/// </remarks>
public sealed class KeyVaultMessageKeyProvider : IMessageKeyProvider
{
    private readonly Uri _keyEncryptionKeyId;
    private readonly Func<Uri, CryptographyClient> _clients;
    private readonly IConfiguration _catalog;
    private readonly ConcurrentDictionary<string, (string Token, MessageKey Key)> _cache = new(StringComparer.Ordinal);
    private readonly ILogger? _logger;
    private readonly KeyVaultTelemetry _telemetry;

    internal KeyVaultMessageKeyProvider(
        Uri keyEncryptionKeyId,
        Func<Uri, CryptographyClient> clients,
        IConfiguration wrappedKeys,
        KeyVaultKeyProviderOptions? options,
        TimeProvider? time,
        IMeterFactory? meters,
        ILogger<KeyVaultMessageKeyProvider>? logger)
    {
        ArgumentNullException.ThrowIfNull(keyEncryptionKeyId);
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(wrappedKeys);
        _keyEncryptionKeyId = keyEncryptionKeyId;
        _clients = clients;
        _catalog = wrappedKeys;
        _logger = logger;
        _telemetry = new KeyVaultTelemetry(meters);
    }

    /// <summary>
    /// Makes a new data key and returns it wrapped by the current version of the Key Vault key. Store the result in the catalog as
    /// <c>Keys:{id}</c> and set <c>CurrentKeyId</c> to start using it. Call it from a deployment step or an operator tool, not per message.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>Text that is safe to store in configuration or source control: it is ciphertext only Key Vault can open.</returns>
    /// <exception cref="KeyVaultKeyProviderException">Key Vault was unreachable or refused the wrap. Nothing is returned.</exception>
    public async ValueTask<string> CreateWrappedKeyAsync(CancellationToken ct)
    {
        var plaintext = RandomNumberGenerator.GetBytes(MessageKey.SizeInBytes);
        try
        {
            // A new client each time: a long-lived version-less client may hold an old key version after a rotation.
            var client = _clients(_keyEncryptionKeyId);
            var result = await client.WrapKeyAsync(KeyWrapAlgorithm.RsaOaep256, plaintext, ct).ConfigureAwait(false);
            if (!Uri.TryCreate(result.KeyId, UriKind.Absolute, out var used) || !WrappedKeyToken.IsVersionOf(used, _keyEncryptionKeyId))
            {
                throw new KeyVaultKeyProviderException(
                    "Key Vault wrapped the key but did not report which version of the configured key it used, so the wrapped key could not be unwrapped after a rotation. Nothing was returned.");
            }

            _telemetry.Call("wrap", succeeded: true);
            return new WrappedKeyToken(used, result.EncryptedKey).Format();
        }
        catch (Exception ex) when (ex is not KeyVaultKeyProviderException && !ct.IsCancellationRequested)
        {
            _telemetry.Call("wrap", succeeded: false);
            if (_logger is not null)
            {
                KeyVaultLog.WrapFailed(_logger, ex, Describe(ex));
            }

            throw new KeyVaultKeyProviderException($"Azure Key Vault could not wrap a new message key ({Describe(ex)}). Check that the identity may wrap with the key and that the vault is reachable.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <inheritdoc />
    public ValueTask<string> GetCurrentKeyIdAsync(ContractKey contract, string? tenant, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return new ValueTask<string>(CurrentKeyId());
    }

    /// <inheritdoc />
    public async ValueTask<MessageKey?> GetKeyAsync(string keyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(keyId);
        ct.ThrowIfCancellationRequested();
        if (!MessageKey.IsValidId(keyId) || _catalog[$"Keys:{keyId}"] is not { Length: > 0 } text)
        {
            return null;
        }

        if (_cache.TryGetValue(keyId, out var cached) && cached.Token == text)
        {
            _telemetry.CacheHit();
            return cached.Key;
        }

        var key = await UnwrapAsync(keyId, text, ct).ConfigureAwait(false);
        _cache[keyId] = (text, key);
        return key;
    }

    private string CurrentKeyId()
    {
        var id = _catalog["CurrentKeyId"];
        if (string.IsNullOrEmpty(id))
        {
            throw new KeyVaultKeyProviderException("The setting 'CurrentKeyId' is missing, so new messages have no key. Set it to the ID of a wrapped key in 'Keys'.");
        }

        if (!MessageKey.IsValidId(id) || string.IsNullOrEmpty(_catalog[$"Keys:{id}"]))
        {
            throw new KeyVaultKeyProviderException(
                $"The setting 'CurrentKeyId' names '{(MessageKey.IsValidId(id) ? id : "(invalid)")}', which has no wrapped key under 'Keys'. Add the wrapped key or change CurrentKeyId.");
        }

        return id;
    }

    private async Task<MessageKey> UnwrapAsync(string keyId, string text, CancellationToken ct)
    {
        if (!WrappedKeyToken.TryParse(text, _keyEncryptionKeyId, out var token, out var problem))
        {
            if (_logger is not null)
            {
                KeyVaultLog.CatalogEntryUnusable(_logger, keyId, problem);
            }

            throw new KeyVaultKeyProviderException($"The wrapped key for message key '{keyId}' is unusable: {problem}.");
        }

        byte[]? material = null;
        try
        {
            var client = _clients(token!.VersionedKeyId);
            var result = await client.UnwrapKeyAsync(KeyWrapAlgorithm.RsaOaep256, token.Wrapped, ct).ConfigureAwait(false);
            material = result.Key;
            if (material.Length != MessageKey.SizeInBytes)
            {
                throw new KeyVaultKeyProviderException($"Key Vault unwrapped message key '{keyId}' to {material.Length} bytes instead of {MessageKey.SizeInBytes}. The catalog value is not a message key; create it with CreateWrappedKeyAsync.");
            }

            _telemetry.Call("unwrap", succeeded: true);
            return new MessageKey(keyId, material);
        }
        catch (Exception ex) when (ex is not KeyVaultKeyProviderException && !ct.IsCancellationRequested)
        {
            _telemetry.Call("unwrap", succeeded: false);
            if (_logger is not null)
            {
                KeyVaultLog.UnwrapFailed(_logger, ex, keyId, Describe(ex));
            }

            throw new KeyVaultKeyProviderException(
                $"Azure Key Vault could not unwrap message key '{keyId}' ({Describe(ex)}). The message is not read or sent in plaintext. Check that the vault is reachable, the key version is enabled and the identity may unwrap with it.", ex);
        }
        finally
        {
            if (material is not null)
            {
                CryptographicOperations.ZeroMemory(material);
            }
        }
    }

    private static string Describe(Exception ex) =>
        ex is RequestFailedException { Status: > 0 } failed ? $"HTTP {failed.Status}{(failed.ErrorCode is { Length: > 0 } code ? " " + code : string.Empty)}" : ex.GetType().Name;
}
