using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Identity;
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
    private readonly UnwrappedKeyCache _cache;
    private readonly TimeProvider _time;
    private readonly TimeSpan _unwrapTimeout;

    // Concurrent requests for one key share one Key Vault call. The lock guards only this dictionary; the call runs outside it.
    private readonly Dictionary<string, TaskCompletionSource<MessageKey>> _inflight = new(StringComparer.Ordinal);
    private readonly Lock _inflightGate = new();

    // A client bound to one key version never changes, so one is kept per version. The cap only bounds a catalog that names many versions.
    private const int MaxVersionClients = 32;
    private readonly Dictionary<Uri, CryptographyClient> _versionClients = [];
    private readonly Lock _versionClientsGate = new();
    private readonly ILogger? _logger;
    private readonly KeyVaultTelemetry _telemetry;

    /// <summary>Creates a provider that reaches Key Vault with <c>DefaultAzureCredential</c>. Most services use <see cref="KeyVaultRegistration.UseKeyVaultKeyProvider"/> instead.</summary>
    /// <param name="keyEncryptionKeyId">The Key Vault key without a version, <c>https://{vault}.vault.azure.net/keys/{name}</c>.</param>
    /// <param name="wrappedKeys">The section holding <c>CurrentKeyId</c> and <c>Keys:{id}</c>.</param>
    /// <param name="options">Provider options, or <see langword="null"/> for the defaults.</param>
    /// <param name="timeProvider">The clock for cache lifetimes and timeouts, or <see langword="null"/> for the system clock.</param>
    /// <param name="meterFactory">Creates the meter, or <see langword="null"/>.</param>
    /// <param name="logger">Receives failure logs, or <see langword="null"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="keyEncryptionKeyId"/> is not an https Key Vault key URI without a version.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An option is outside its bounds.</exception>
    public KeyVaultMessageKeyProvider(
        Uri keyEncryptionKeyId,
        IConfiguration wrappedKeys,
        KeyVaultKeyProviderOptions? options = null,
        TimeProvider? timeProvider = null,
        IMeterFactory? meterFactory = null,
        ILogger<KeyVaultMessageKeyProvider>? logger = null)
        : this(keyEncryptionKeyId, CredentialClients(options), wrappedKeys, options, timeProvider, meterFactory, logger)
    {
    }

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
        ValidateKeyEncryptionKeyId(keyEncryptionKeyId);
        options ??= new KeyVaultKeyProviderOptions();
        options.Validate();
        _time = time ?? TimeProvider.System;
        _cache = new UnwrappedKeyCache(options.CacheCapacity, options.CacheLifetime, _time);
        _unwrapTimeout = options.UnwrapTimeout;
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

    /// <summary>Checks that the current key unwraps: the setting names a wrapped key, Key Vault is reachable and the identity may unwrap it. Use it at start-up or in a health check.</summary>
    /// <param name="ct">Cancels the check.</param>
    /// <returns>A task that completes when the key unwrapped.</returns>
    /// <exception cref="KeyVaultKeyProviderException">The current key is missing, unusable or could not be unwrapped.</exception>
    public async ValueTask CheckAsync(CancellationToken ct)
    {
        var id = CurrentKeyId();
        if (await GetKeyAsync(id, ct).ConfigureAwait(false) is null)
        {
            throw new KeyVaultKeyProviderException($"The current message key '{id}' has no wrapped key under 'Keys'.");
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

        if (_cache.TryGet(keyId, text) is { } cached)
        {
            _telemetry.CacheHit();
            return cached;
        }

        return await Join(keyId, text).WaitAsync(ct).ConfigureAwait(false);
    }

    internal static void ValidateKeyEncryptionKeyId(Uri keyId)
    {
        var segments = keyId.IsAbsoluteUri ? keyId.AbsolutePath.Trim('/').Split('/') : [];
        if (!keyId.IsAbsoluteUri
            || keyId.Scheme != Uri.UriSchemeHttps
            || keyId.Query.Length > 0
            || keyId.Fragment.Length > 0
            || segments.Length != 2
            || segments[0] != "keys"
            || segments[1].Length == 0)
        {
            throw new ArgumentException(
                "The Key Vault key must be https://{vault}.vault.azure.net/keys/{name} with no version, query or fragment. A version is read from each wrapped key, so a pinned version would stop rotation working.",
                nameof(keyId));
        }
    }

    private static Func<Uri, CryptographyClient> CredentialClients(KeyVaultKeyProviderOptions? options)
    {
        // One credential for every client, so tokens are cached once. DefaultAzureCredential picks managed identity in Azure.
        var credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions { ManagedIdentityClientId = options?.ManagedIdentityClientId });
        return uri => new CryptographyClient(uri, credential);
    }

    private CryptographyClient VersionClient(Uri versionedKeyId)
    {
        lock (_versionClientsGate)
        {
            if (!_versionClients.TryGetValue(versionedKeyId, out var client))
            {
                if (_versionClients.Count >= MaxVersionClients)
                {
                    _versionClients.Clear();
                }

                client = _clients(versionedKeyId);
                _versionClients[versionedKeyId] = client;
            }

            return client;
        }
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

    private Task<MessageKey> Join(string keyId, string text)
    {
        var flightKey = string.Concat(keyId, "|", text);
        TaskCompletionSource<MessageKey> flight;
        bool owner;
        lock (_inflightGate)
        {
            owner = !_inflight.TryGetValue(flightKey, out flight!);
            if (owner)
            {
                flight = new TaskCompletionSource<MessageKey>(TaskCreationOptions.RunContinuationsAsynchronously);
                _inflight[flightKey] = flight;
            }
        }

        if (owner)
        {
            _ = RunLoadAsync(keyId, text, flightKey, flight);
        }

        return flight.Task;
    }

    private async Task RunLoadAsync(string keyId, string text, string flightKey, TaskCompletionSource<MessageKey> flight)
    {
        try
        {
            // The shared call is bounded by its own timeout, not by any one caller's token: one caller giving up must not fail the others.
            using var timeout = new CancellationTokenSource(_unwrapTimeout, _time);
            var key = await UnwrapAsync(keyId, text, timeout.Token).ConfigureAwait(false);
            _cache.Add(keyId, text, key);
            Finish(flightKey);
            flight.SetResult(key);
        }
        catch (Exception ex)
        {
            Finish(flightKey);
            flight.SetException(ex);
            _ = flight.Task.Exception;
        }
    }

    private void Finish(string flightKey)
    {
        lock (_inflightGate)
        {
            _inflight.Remove(flightKey);
        }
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
            var client = VersionClient(token.VersionedKeyId);
            var result = await client.UnwrapKeyAsync(KeyWrapAlgorithm.RsaOaep256, token.Wrapped, ct).ConfigureAwait(false);
            material = result.Key;
            if (material.Length != MessageKey.SizeInBytes)
            {
                throw new KeyVaultKeyProviderException($"Key Vault unwrapped message key '{keyId}' to {material.Length} bytes instead of {MessageKey.SizeInBytes}. The catalog value is not a message key; create it with CreateWrappedKeyAsync.");
            }

            _telemetry.Call("unwrap", succeeded: true);
            return new MessageKey(keyId, material);
        }
        catch (Exception ex) when (ex is not KeyVaultKeyProviderException)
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
        ex is OperationCanceledException ? "no answer within the unwrap timeout" :
        ex is RequestFailedException { Status: > 0 } failed ? $"HTTP {failed.Status}{(failed.ErrorCode is { Length: > 0 } code ? " " + code : string.Empty)}" : ex.GetType().Name;
}
