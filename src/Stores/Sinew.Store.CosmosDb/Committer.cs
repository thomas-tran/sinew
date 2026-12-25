using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;

namespace Sinew.Store.CosmosDb;

/// <summary>One write of a commit.</summary>
/// <param name="Add">Adds the operation to a batch. Runs once per attempt.</param>
/// <param name="Bytes">The size of the document, where the store knows it.</param>
/// <param name="OnConflict">What a conflict on this document means to the caller.</param>
/// <param name="IsEnlisted">Whether the application added it. Then <paramref name="OnConflict"/> explains every refusal, not only a conflict.</param>
internal sealed record CommitOperation(Action<TransactionalBatch> Add, int Bytes, Func<HttpStatusCode, Exception> OnConflict, bool IsEnlisted = false);

/// <summary>Everything a transaction writes.</summary>
internal sealed class CommitPlan
{
    /// <summary>Outbox rows, which get their sequence when the plan runs.</summary>
    public required IReadOnlyList<OutboxDocument> Rows { get; init; }

    /// <summary>
    /// Committed rows this transaction cancelled, by ID, with the ETag it holds them by. A row staged again under the same ID replaces
    /// the cancelled one, because a batch need not accept a delete and a create of one ID.
    /// </summary>
    public required IReadOnlyDictionary<string, string> CancelledRows { get; init; }

    public required IReadOnlyList<CommitOperation> BeforeRows { get; init; }

    public required IReadOnlyList<CommitOperation> AfterRows { get; init; }

    /// <summary>A document of this plan that keeps its commit ID after the commit, read to learn whether a commit without an answer was applied.</summary>
    public required string WitnessId { get; init; }

    public required string CommitId { get; init; }
}

/// <summary>
/// Runs commits as transactional batches. Outbox rows are numbered from one document that every commit replaces by its ETag, so the
/// order of sequences is the order of commits. Commits of one process queue here; processes compete for the document.
/// </summary>
#pragma warning disable CA1001 // SemaphoreSlim allocates a wait handle only when AvailableWaitHandle is read, which nothing here does, so there is nothing to dispose.
internal sealed class Committer(CosmosPartition partition, CosmosDbTelemetry telemetry)
#pragma warning restore CA1001
{
    public const int MaxOperations = 100;

    private const int MaxBytes = 2 * 1024 * 1024;
    private const int MaxSequenceAttempts = 60;
    private const int MaxSends = 4;

    private static readonly TimeSpan FirstWait = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan LongestResendWait = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _gate = new(1);
    private SequenceDocument? _sequence;
    private bool _sequenceKnown;

    public async Task CommitAsync(CommitPlan plan, CancellationToken ct)
    {
        if (plan.Rows.Count == 0)
        {
            var operations = plan.BeforeRows.Concat(plan.AfterRows).ToList();
            RequireFits(operations);
            var result = await SendAsync(plan, operations, ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw Refusal(result, operations);
            }

            return;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await CommitRowsAsync(plan, ct).ConfigureAwait(false);
        }
        catch
        {
            _sequenceKnown = false;
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CommitRowsAsync(CommitPlan plan, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxSequenceAttempts; attempt++)
        {
            if (!_sequenceKnown)
            {
                _sequence = await partition.ReadAsync<SequenceDocument>(DocumentId.Sequence, ct).ConfigureAwait(false);
                _sequenceKnown = true;
            }

            var last = _sequence?.Value ?? 0;
            var operations = Number(plan, last);
            RequireFits(operations);
            var result = await SendAsync(plan, operations, ct).ConfigureAwait(false);
            if (result.Succeeded)
            {
                _sequence = new SequenceDocument { Id = DocumentId.Sequence, Value = last + plan.Rows.Count, ETag = result.FirstETag };
                _sequenceKnown = result.FirstETag is not null;
                return;
            }

            _sequenceKnown = false;
            if (!result.IsConflict || result.FailedIndex != 0)
            {
                throw Refusal(result, operations);
            }

            telemetry.SequenceConflict();
            await Backoff.WaitAsync(attempt, FirstWait, LongestWait, ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException(
            $"The transaction was not committed: in {MaxSequenceAttempts} attempts another process committed outbox messages first. One partition of the store takes one such commit at a time. Lower the number of processes that commit at once, or give services their own partition.");
    }

    public static InvalidOperationException CancelLost() => new(
        $"The transaction was not committed: it was open longer than {nameof(CosmosDbStoreOptions)}.{nameof(CosmosDbStoreOptions.LockDuration)} and a message it had cancelled was claimed for sending meanwhile. Shorten the transaction or raise the duration.");

    private List<CommitOperation> Number(CommitPlan plan, long last)
    {
        var next = new SequenceDocument { Id = DocumentId.Sequence, Value = last + plan.Rows.Count, CommitId = plan.CommitId };
        var bytes = partition.Serialize(next);
        List<CommitOperation> operations =
        [
            new(_sequence is null ? CosmosPartition.Create(bytes) : CosmosPartition.Replace(next.Id, bytes, _sequence.ETag!), bytes.Length, Unexpected),
            .. plan.BeforeRows,
        ];
        foreach (var row in plan.Rows)
        {
            row.Sequence = ++last;
            row.ClaimKey = OutboxDocument.ClaimKeyOf(row.Shard, last);
            var document = partition.Serialize(row);
            operations.Add(plan.CancelledRows.TryGetValue(row.Id, out var etag)
                ? new(CosmosPartition.Replace(row.Id, document, etag), document.Length, static _ => CancelLost())
                : new(CosmosPartition.Create(document), document.Length, status => status == HttpStatusCode.Conflict
                    ? new MessageIdInUseException(row.MessageId)
                    : Unexpected(status)));
        }

        operations.AddRange(plan.AfterRows);
        return operations;
    }

    /// <summary>
    /// Sends the batch until the service says what became of it. Every batch has an operation that can be applied only once, so sending
    /// it again is safe. A conflict may be the trace of an earlier send, this method's or the client's own, whose response was lost: the
    /// witness document tells.
    /// </summary>
    private async Task<BatchResult> SendAsync(CommitPlan plan, IReadOnlyList<CommitOperation> operations, CancellationToken ct)
    {
        for (var send = 1; ; send++)
        {
            try
            {
                var result = await partition.ExecuteAsync(operations.Select(static operation => operation.Add), ct).ConfigureAwait(false);
                return result.IsConflict && await WasCommittedAsync(plan, ct).ConfigureAwait(false) ? BatchResult.Applied(null) : result;
            }
            catch (Exception exception) when (CosmosPartition.IsOutcomeUnknown(exception, ct))
            {
                if (send == MaxSends)
                {
                    if (await WasCommittedAsync(plan, ct).ConfigureAwait(false))
                    {
                        return BatchResult.Applied(null);
                    }

                    throw new InvalidOperationException(
                        $"Azure Cosmos DB did not say whether the transaction was committed, in {MaxSends} attempts. It may have been. Repeat the work under the same message ID or idempotency key: a committed first attempt is then recognised.",
                        exception);
                }
            }

            await Backoff.WaitAsync(send, TimeSpan.FromMilliseconds(100), LongestResendWait, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> WasCommittedAsync(CommitPlan plan, CancellationToken ct) =>
        (await partition.ReadAsync<WitnessDocument>(plan.WitnessId, ct).ConfigureAwait(false))?.CommitId == plan.CommitId;

    private static void RequireFits(List<CommitOperation> operations)
    {
        if (operations.Count > MaxOperations)
        {
            throw new InvalidOperationException(
                $"The transaction needs {operations.Count} operations and Azure Cosmos DB takes {MaxOperations} in one transaction. Nothing was committed. Each staged message, saga, inbox record, receipt, schedule, quarantine record, lock and enlisted write is one, and the outbox sequence is one more. Split the work into several transactions.");
        }

        var bytes = operations.Sum(static operation => (long)operation.Bytes);
        if (bytes > MaxBytes)
        {
            throw TooLarge();
        }
    }

    private static InvalidOperationException TooLarge() => new(
        "The transaction is larger than the 2 MB Azure Cosmos DB takes in one transaction. Nothing was committed. Payloads are stored as Base64, which adds a third. Send smaller messages, use a claim check, or split the work into several transactions.");

    private static Exception Refusal(BatchResult result, List<CommitOperation> operations) => result switch
    {
        { Status: HttpStatusCode.RequestEntityTooLarge } => TooLarge(),
        { IsConflict: true } => operations[result.FailedIndex].OnConflict(result.Status),
        { FailedIndex: >= 0 } when result.Status != HttpStatusCode.TooManyRequests && operations[result.FailedIndex].IsEnlisted =>
            operations[result.FailedIndex].OnConflict(result.Status),
        _ => CosmosPartition.Failure(result.Status, 0, result.ActivityId, 0, "commit a transaction. Nothing was committed"),
    };

    private static CosmosException Unexpected(HttpStatusCode status) =>
        CosmosPartition.Failure(status, 0, null, 0, "commit a transaction. Nothing was committed");
}

/// <summary>Any document of the store, read for its commit ID only.</summary>
internal sealed class WitnessDocument : StoreDocument
{
    public override string SinewType => "";
}

/// <summary>The outbox already holds the message ID. Its own type, so a quarantine release can tell it from other failures.</summary>
internal sealed class MessageIdInUseException(string messageId) : InvalidOperationException(
    $"Message ID '{messageId}' is already in the outbox for this tenant. A message ID is unique within its tenant; stage a message once, or choose another ID.");
