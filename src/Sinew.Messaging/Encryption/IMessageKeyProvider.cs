using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>
/// Supplies the data-encryption keys for message payloads. Sinew never stores, generates or rotates keys: where they live,
/// who may read them and when they are retired is the operator's decision, implemented behind this interface (a vault, a KMS,
/// a secret store, configuration).
/// </summary>
/// <remarks>
/// Both methods are asynchronous so an implementation can call a remote service. Sinew calls them on the staging path and on
/// the receive path for every encrypted message, so an implementation should cache. A call that throws is treated as a
/// transient outage: nothing is staged, or the message is redelivered. Report a key that does not exist by returning
/// <see langword="null"/> from <see cref="GetKeyAsync"/>, not by throwing.
/// </remarks>
public interface IMessageKeyProvider
{
    /// <summary>The ID of the key new messages for a contract and tenant are encrypted with.</summary>
    /// <param name="contract">The contract of the message being staged.</param>
    /// <param name="tenant">The tenant of the message, or <see langword="null"/>. An implementation may use a different key per tenant.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A valid key ID (see <see cref="MessageKey.IsValidId"/>) that <see cref="GetKeyAsync"/> resolves.</returns>
    ValueTask<string> GetCurrentKeyIdAsync(ContractKey contract, string? tenant, CancellationToken ct);

    /// <summary>Resolves a key by the ID carried in an envelope. Retired keys must still resolve until every message encrypted with them is gone.</summary>
    /// <param name="keyId">A valid key ID from an envelope.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The key whose <see cref="MessageKey.Id"/> equals <paramref name="keyId"/>, or <see langword="null"/> when this provider does not know it (never existed, disabled or destroyed).</returns>
    ValueTask<MessageKey?> GetKeyAsync(string keyId, CancellationToken ct);
}
