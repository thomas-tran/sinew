using System;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Infrastructure;

namespace Sinew.Messaging;

/// <summary>What <see cref="IdempotentExecutor"/> did with a keyed request.</summary>
public enum IdempotencyStatus
{
    /// <summary>First time: the work ran and its result was stored in the same transaction.</summary>
    Executed,

    /// <summary>The key committed before with the same request: the stored result is returned and the work did not run.</summary>
    Replayed,

    /// <summary>The key was used before for a different request. Nothing ran.</summary>
    RequestMismatch,

    /// <summary>Another request with the same key did not finish within <see cref="IdempotencyOptions.ConcurrentWait"/>. Nothing ran; retrying later is safe.</summary>
    InProgress,

    /// <summary>The work returned no result and was rolled back, so the key is still free.</summary>
    Declined,
}

/// <summary>The outcome of a keyed request with an opaque result.</summary>
/// <param name="Status">What happened.</param>
/// <param name="Result">The result bytes for <see cref="IdempotencyStatus.Executed"/> and <see cref="IdempotencyStatus.Replayed"/>, otherwise <see langword="null"/>.</param>
public readonly record struct IdempotencyResult(IdempotencyStatus Status, ReadOnlyMemory<byte>? Result);

/// <summary>The outcome of a keyed request with a typed result.</summary>
/// <typeparam name="T">The result type.</typeparam>
/// <param name="Status">What happened.</param>
/// <param name="Value">The result for <see cref="IdempotencyStatus.Executed"/> and <see cref="IdempotencyStatus.Replayed"/>, otherwise default.</param>
public readonly record struct IdempotencyResult<T>(IdempotencyStatus Status, T? Value);

/// <summary>
/// Runs work once per idempotency key. The receipt is claimed before the work and completed after it, in the store transaction that
/// holds the work's own writes and staged events, so they commit or roll back together: a crash at any point leaves either everything
/// or nothing, and a retry is safe.
/// </summary>
/// <remarks>
/// <para>
/// The receipt key is the tenant of the current caller, a scope you choose (for example the command name) and the caller's key.
/// Keys are opaque text. They are not message ids.
/// </para>
/// <para>
/// With no current transaction (see <see cref="StoreTransactionAccessor"/>) the executor opens one, makes it current for the work and
/// commits it. With a current transaction it joins it: the owner commits, and must roll back if the work throws, because a receipt
/// claimed but never completed would otherwise commit. A failed attempt in an owned transaction rolls back, so only a result that was
/// committed is ever replayed.
/// </para>
/// </remarks>
public sealed class IdempotentExecutor
{
    private readonly IMessageStore _store;
    private readonly StoreTransactionAccessor _transactions;
    private readonly ICallerContextAccessor _caller;
    private readonly TimeProvider _time;
    private readonly IdempotencyOptions _options;
    private readonly MessagingTelemetry _telemetry;

    internal IdempotentExecutor(
        IMessageStore store,
        StoreTransactionAccessor transactions,
        ICallerContextAccessor caller,
        TimeProvider time,
        IdempotencyOptions options,
        MessagingTelemetry telemetry)
    {
        _store = store;
        _transactions = transactions;
        _caller = caller;
        _time = time;
        _options = options;
        _telemetry = telemetry;
    }

    /// <summary>Runs <paramref name="work"/> once for the key, or returns the stored result of the run that already committed.</summary>
    /// <param name="scope">What the key is unique within, for example a command name.</param>
    /// <param name="key">The caller's idempotency key.</param>
    /// <param name="requestHash">A hash of the request. A repeat with another hash is a <see cref="IdempotencyStatus.RequestMismatch"/>.</param>
    /// <param name="work">The work. Return the result bytes to store, or <see langword="null"/> to roll back and leave the key free.</param>
    /// <param name="window">How long the receipt is kept, or <see langword="null"/> for <see cref="IdempotencyOptions.DefaultWindow"/>.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>What happened, and the result when there is one.</returns>
    /// <exception cref="InvalidOperationException">The store has no receipt support, or <paramref name="work"/> declined inside a joined transaction.</exception>
    public async ValueTask<IdempotencyResult> ExecuteAsync(
        string scope,
        string key,
        byte[] requestHash,
        Func<CancellationToken, ValueTask<byte[]?>> work,
        TimeSpan? window = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(requestHash);
        ArgumentNullException.ThrowIfNull(work);
        var retention = window ?? _options.DefaultWindow;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero);
        _transactions.ThrowIfNoStore();
        var receipt = new ReceiptKey(_caller.Current.Tenant, scope, key);

        var result = _transactions.Current is { } joined
            ? await RunJoinedAsync(joined, receipt, requestHash, work, retention, ct).ConfigureAwait(false)
            : await RunOwnedAsync(receipt, requestHash, work, retention, ct).ConfigureAwait(false);
        _telemetry.IdempotentRequest(result.Status switch
        {
            IdempotencyStatus.Executed => "executed",
            IdempotencyStatus.Replayed => "replayed",
            IdempotencyStatus.RequestMismatch => "mismatch",
            IdempotencyStatus.InProgress => "in-progress",
            _ => "declined",
        });
        return result;
    }

    /// <summary>
    /// Typed form: the request hash is the SHA-256 of the request serialized with <paramref name="requestInfo"/>, and the result is stored as
    /// JSON with <paramref name="resultInfo"/>. Hashing the typed request, not the wire bytes, makes the comparison ignore formatting
    /// and property order differences in what the client sent.
    /// </summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="scope">What the key is unique within.</param>
    /// <param name="key">The caller's idempotency key.</param>
    /// <param name="request">The request, hashed to detect a key reused for another request.</param>
    /// <param name="work">The work.</param>
    /// <param name="requestInfo">Source-generated metadata for <typeparamref name="TRequest"/>.</param>
    /// <param name="resultInfo">Source-generated metadata for <typeparamref name="TResult"/>.</param>
    /// <param name="window">How long the receipt is kept, or <see langword="null"/> for the default.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>What happened, and the result when there is one.</returns>
    public async ValueTask<IdempotencyResult<TResult>> ExecuteAsync<TRequest, TResult>(
        string scope,
        string key,
        TRequest request,
        Func<CancellationToken, ValueTask<TResult>> work,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResult> resultInfo,
        TimeSpan? window = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(requestInfo);
        ArgumentNullException.ThrowIfNull(resultInfo);
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, requestInfo));

        var outcome = await ExecuteAsync(
            scope,
            key,
            hash,
            async token => JsonSerializer.SerializeToUtf8Bytes(await work(token).ConfigureAwait(false), resultInfo),
            window,
            ct).ConfigureAwait(false);

        return new IdempotencyResult<TResult>(
            outcome.Status,
            outcome.Result is null ? default : JsonSerializer.Deserialize(outcome.Result.Value.Span, resultInfo));
    }

    /// <summary>
    /// Deletes receipts whose window has passed. Correctness does not depend on it, because a claim ignores an expired receipt; it only
    /// bounds storage. The retention loop calls it when <see cref="RetentionOptions.ExpiredReceipts"/> is set.
    /// </summary>
    /// <param name="maxRecords">The most receipts to delete in one call.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>How many were deleted.</returns>
    public async ValueTask<int> PurgeExpiredAsync(int maxRecords, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        var transaction = await _store.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            var purged = await Receipts(transaction).PurgeReceiptsAsync(maxRecords, ct).ConfigureAwait(false);
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return purged;
        }
    }

    private async ValueTask<IdempotencyResult> RunOwnedAsync(
        ReceiptKey receipt, byte[] requestHash, Func<CancellationToken, ValueTask<byte[]?>> work, TimeSpan retention, CancellationToken ct)
    {
        var own = await _store.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (own.ConfigureAwait(false))
        {
            ReceiptClaim claim;

            // A duplicate waits inside the claim for the first request's transaction. The wait is bounded on the injected clock so a
            // stuck first request turns into InProgress instead of holding every duplicate.
            using var wait = new CancellationTokenSource(_options.ConcurrentWait, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, wait.Token);
            try
            {
                claim = await Receipts(own).ClaimReceiptAsync(receipt, requestHash, retention, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (wait.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return new IdempotencyResult(IdempotencyStatus.InProgress, null);
            }

            if (claim.Outcome != ReceiptOutcome.Claimed)
            {
                return Finished(claim);
            }

            byte[]? output;
            using (_transactions.Use(own))
            {
                output = await work(ct).ConfigureAwait(false);
            }

            if (output is null)
            {
                // Leaving without a commit rolls back the claim and every write the work made.
                return new IdempotencyResult(IdempotencyStatus.Declined, null);
            }

            await Receipts(own).CompleteReceiptAsync(receipt, output, ct).ConfigureAwait(false);

            // Once the commit starts the caller can no longer take the work back, so it ignores the caller token and the outcome
            // is never ambiguous.
            await own.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            return new IdempotencyResult(IdempotencyStatus.Executed, output);
        }
    }

    private async ValueTask<IdempotencyResult> RunJoinedAsync(
        IStoreTransaction joined, ReceiptKey receipt, byte[] requestHash, Func<CancellationToken, ValueTask<byte[]?>> work, TimeSpan retention, CancellationToken ct)
    {
        // No timed wait here: cancelling a statement inside the owner's transaction can abort the whole transaction in a database.
        var claim = await Receipts(joined).ClaimReceiptAsync(receipt, requestHash, retention, ct).ConfigureAwait(false);
        if (claim.Outcome != ReceiptOutcome.Claimed)
        {
            return Finished(claim);
        }

        var output = await work(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "The work declined inside a joined transaction, but the executor cannot roll back a transaction it does not own, so the claimed receipt would commit without a result. Throw instead, so the owner rolls back.");
        await Receipts(joined).CompleteReceiptAsync(receipt, output, ct).ConfigureAwait(false);
        return new IdempotencyResult(IdempotencyStatus.Executed, output);
    }

    private static IdempotencyResult Finished(ReceiptClaim claim) =>
        claim.Outcome == ReceiptOutcome.Replay
            ? new IdempotencyResult(IdempotencyStatus.Replayed, claim.Result)
            : new IdempotencyResult(IdempotencyStatus.RequestMismatch, null);

    private IReceiptTransaction Receipts(IStoreTransaction transaction) =>
        transaction as IReceiptTransaction
        ?? throw new InvalidOperationException($"The message store ({_store.GetType().Name}) does not support idempotency receipts: its transactions do not implement IReceiptTransaction.");
}
