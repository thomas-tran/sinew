using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>Identifies one idempotent operation: who asked (tenant), what for (scope) and which key the caller chose.</summary>
/// <param name="Tenant">The tenant, or <see langword="null"/>. Stored as the empty string.</param>
/// <param name="Scope">What the key is unique within, for example a command name or an HTTP route plus caller. Text, so any naming scheme fits.</param>
/// <param name="Key">The caller's idempotency key.</param>
public readonly record struct ReceiptKey(string? Tenant, string Scope, string Key);

/// <summary>What <see cref="IReceiptTransaction.ClaimReceiptAsync"/> found.</summary>
public enum ReceiptOutcome
{
    /// <summary>First time: the caller runs the work and completes the receipt in this transaction.</summary>
    Claimed,

    /// <summary>The work already committed with the same request: return the stored result and do not run it.</summary>
    Replay,

    /// <summary>The key was used before for a different request: refuse.</summary>
    RequestMismatch,
}

/// <summary>The result of claiming a receipt.</summary>
/// <param name="Outcome">What was found.</param>
/// <param name="Result">The stored result bytes when <paramref name="Outcome"/> is <see cref="ReceiptOutcome.Replay"/>, otherwise <see langword="null"/>.</param>
public readonly record struct ReceiptClaim(ReceiptOutcome Outcome, ReadOnlyMemory<byte>? Result);

/// <summary>
/// Idempotency receipts, implemented by the <see cref="IStoreTransaction"/> of stores that support them. A separate interface so a store
/// can add receipts without breaking its existing implementation; the transaction is tested with <c>is</c>.
/// </summary>
/// <remarks>
/// A receipt is claimed first and completed later in the same transaction, so a concurrent duplicate waits for the first transaction
/// to end, as an inbox record does, and then sees its outcome: a replay if it committed, a fresh claim if it rolled back. The
/// result is opaque bytes; the caller decides how to serialize it.
/// </remarks>
public interface IReceiptTransaction
{
    /// <summary>
    /// Claims the key. A receipt older than its retention counts as absent and is replaced. A concurrent claim of the same key waits for
    /// the holder's transaction to end.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="requestHash">A hash of the request, compared on a repeat to detect a key reused for a different request.</param>
    /// <param name="retention">How long the receipt is kept after this transaction, measured on the store's clock.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>What was found.</returns>
    /// <exception cref="InvalidOperationException">A committed receipt was never completed. Only a transaction joined by code that commits without completing can leave one.</exception>
    ValueTask<ReceiptClaim> ClaimReceiptAsync(ReceiptKey key, byte[] requestHash, TimeSpan retention, CancellationToken ct);

    /// <summary>Stores the result of a receipt this transaction claimed. It becomes visible when the transaction commits.</summary>
    /// <param name="key">The key.</param>
    /// <param name="result">The result bytes a repeat returns.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <exception cref="InvalidOperationException">This transaction did not claim the key.</exception>
    ValueTask CompleteReceiptAsync(ReceiptKey key, byte[] result, CancellationToken ct);

    /// <summary>Deletes receipts whose retention has passed. Correctness does not depend on it: an expired receipt is ignored at claim time.</summary>
    /// <param name="maxRecords">The most receipts to delete.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many were deleted.</returns>
    ValueTask<int> PurgeReceiptsAsync(int maxRecords, CancellationToken ct);
}
