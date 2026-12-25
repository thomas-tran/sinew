using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Testing.Conformance;

/// <summary>
/// Conformance cases for retention (<see cref="IRetentionStore"/>) and for the outbox backlog query (<see cref="IOutboxBacklogStore"/>).
/// Derive a test class and implement <see cref="CreateStoreAsync"/>. Opt-in and separate from <see cref="StoreConformanceTests"/>, like
/// the quarantine and receipt kits: a store that has no retention yet does not have to pass these, and a store that has it must. The
/// cases for quarantine and receipts skip, with the reason, when the store has no such records.
/// </summary>
public abstract class RetentionStoreConformanceTests : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    /// <summary>The clock the store under test reads.</summary>
    protected FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));

    /// <summary>The store under test, empty at the start of every case.</summary>
    protected IMessageStore Store => _store ?? throw new InvalidOperationException("The store is created in InitializeAsync.");

    /// <summary>
    /// The most outbox rows the store takes in one transaction. Default unlimited. A store with a limit (a transactional batch of
    /// Azure Cosmos DB holds 100 operations) returns it, and cases that need more rows stage them in several transactions.
    /// </summary>
    protected virtual int MaxRowsPerTransaction => int.MaxValue;

    private IMessageStore? _store;

    /// <summary>Creates an empty store that reads <paramref name="time"/>. It must implement <see cref="IRetentionStore"/> and <see cref="IOutboxBacklogStore"/>.</summary>
    /// <param name="time">The clock.</param>
    /// <param name="ct">Cancels creation.</param>
    /// <returns>The store.</returns>
    protected abstract ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct);

    /// <inheritdoc />
    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync(Time, CancellationToken.None);

    /// <inheritdoc />
    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return default;
    }

    private IRetentionStore Retention =>
        Store as IRetentionStore ?? throw new InvalidOperationException($"{Store.GetType().Name} does not implement IRetentionStore.");

    private IOutboxBacklogStore Backlog =>
        Store as IOutboxBacklogStore ?? throw new InvalidOperationException($"{Store.GetType().Name} does not implement IOutboxBacklogStore.");

    /// <summary>A sent outbox row older than the age is deleted, and its message ID can be staged again, which shows the row is gone.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_sent_outbox_row_past_the_age_is_deleted()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message();
        await StageAndSend([message], guard.Token);

        Time.Advance(Hour + TimeSpan.FromSeconds(1));
        var deleted = await Retention.DeleteSentOutboxAsync(Hour, 10, guard.Token);

        Assert.Equal(1, deleted);
        await StageAndCommit(message, guard.Token);
    }

    /// <summary>A sent row inside the age is kept; the age counts from the moment it was sent, not from when it was staged.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_sent_outbox_row_inside_the_age_is_kept_and_counts_from_the_send()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message();
        await StageAndCommit(message, guard.Token);
        Time.Advance(TimeSpan.FromDays(3));
        await Send(guard.Token);

        Time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(0, await Retention.DeleteSentOutboxAsync(Hour, 10, guard.Token));

        Time.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(1, await Retention.DeleteSentOutboxAsync(Hour, 10, guard.Token));
    }

    /// <summary>A row exactly as old as the age is kept: deletion needs the row to be strictly older.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_sent_outbox_row_exactly_at_the_age_is_kept()
    {
        using var guard = new CancellationTokenSource(Guard);
        await StageAndSend([Message()], guard.Token);

        Time.Advance(Hour);

        Assert.Equal(0, await Retention.DeleteSentOutboxAsync(Hour, 10, guard.Token));
    }

    /// <summary>A row that was not sent is never deleted, however old it is and whether or not a relay holds it.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_never_deletes_an_outbox_row_that_was_not_sent()
    {
        using var guard = new CancellationTokenSource(Guard);
        await StageAndCommit(Message(shard: 0), guard.Token);
        await StageAndCommit(Message(shard: 1), guard.Token);
        await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromSeconds(30)), guard.Token);

        Time.Advance(TimeSpan.FromDays(400));

        Assert.Equal(0, await Retention.DeleteSentOutboxAsync(Hour, 10, guard.Token));
        Assert.Equal(2, (await Backlog.GetOutboxBacklogAsync(guard.Token)).Pending);
    }

    /// <summary>One call deletes at most the number asked for, so a caller bounds the work of a cycle.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_outbox_delete_stops_at_the_row_limit()
    {
        using var guard = new CancellationTokenSource(Guard);
        await StageAndSend(Enumerable.Range(0, 5).Select(_ => Message()).ToArray(), guard.Token);
        Time.Advance(TimeSpan.FromDays(1));

        Assert.Equal(2, await Retention.DeleteSentOutboxAsync(Hour, 2, guard.Token));
        Assert.Equal(2, await Retention.DeleteSentOutboxAsync(Hour, 2, guard.Token));
        Assert.Equal(1, await Retention.DeleteSentOutboxAsync(Hour, 2, guard.Token));
        Assert.Equal(0, await Retention.DeleteSentOutboxAsync(Hour, 2, guard.Token));
    }

    /// <summary>Inside the window a redelivery is still recognised as a duplicate: the record is not deleted.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_inbox_record_inside_the_window_still_deduplicates()
    {
        using var guard = new CancellationTokenSource(Guard);
        var entry = Inbox("m-1");
        await RecordAndCommit(entry, guard.Token);

        Time.Advance(TimeSpan.FromMinutes(59));

        Assert.Equal(0, await Retention.DeleteInboxAsync(Hour, 10, guard.Token));
        Assert.Equal(InboxOutcome.Duplicate, await RecordAndCommit(entry, guard.Token));
    }

    /// <summary>A record exactly as old as the window is kept.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_inbox_record_exactly_at_the_window_is_kept()
    {
        using var guard = new CancellationTokenSource(Guard);
        var entry = Inbox("m-1");
        await RecordAndCommit(entry, guard.Token);

        Time.Advance(Hour);

        Assert.Equal(0, await Retention.DeleteInboxAsync(Hour, 10, guard.Token));
        Assert.Equal(InboxOutcome.Duplicate, await RecordAndCommit(entry, guard.Token));
    }

    /// <summary>Past the window the record is deleted, and a redelivery is handled as a first delivery. That is the documented cost of retention.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_inbox_record_past_the_window_is_deleted_and_the_message_is_handled_again()
    {
        using var guard = new CancellationTokenSource(Guard);
        var entry = Inbox("m-1");
        await RecordAndCommit(entry, guard.Token);

        Time.Advance(Hour + TimeSpan.FromSeconds(1));

        Assert.Equal(1, await Retention.DeleteInboxAsync(Hour, 10, guard.Token));
        Assert.Equal(InboxOutcome.Recorded, await RecordAndCommit(entry, guard.Token));
    }

    /// <summary>The window counts from the first delivery: a duplicate seen later does not extend it.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_inbox_window_counts_from_the_first_delivery_not_from_a_duplicate()
    {
        using var guard = new CancellationTokenSource(Guard);
        var entry = Inbox("m-1");
        await RecordAndCommit(entry, guard.Token);
        Time.Advance(TimeSpan.FromMinutes(50));
        Assert.Equal(InboxOutcome.Duplicate, await RecordAndCommit(entry, guard.Token));

        Time.Advance(TimeSpan.FromMinutes(11));

        Assert.Equal(1, await Retention.DeleteInboxAsync(Hour, 10, guard.Token));
    }

    /// <summary>
    /// A record whose transaction has not committed is not deleted and does not block a delete of the others. The open record's key sorts
    /// after the old one's: SQL Server holds a key-range lock for the dedupe check, which makes a delete of the key just above an open
    /// insert wait for that transaction, and the kit does not ask a store to avoid that.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_inbox_delete_skips_a_record_an_open_transaction_is_still_writing()
    {
        using var guard = new CancellationTokenSource(Guard);
        await RecordAndCommit(Inbox("a-old"), guard.Token);
        Time.Advance(TimeSpan.FromDays(1));
        await using var open = await Store.BeginTransactionAsync(guard.Token);
        await open.RecordInboxAsync(Inbox("z-new"), guard.Token);

        var deleted = await Retention.DeleteInboxAsync(Hour, 10, guard.Token);

        Assert.Equal(1, deleted);
    }

    /// <summary>One call deletes at most the number asked for.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_inbox_delete_stops_at_the_row_limit()
    {
        using var guard = new CancellationTokenSource(Guard);
        for (var i = 0; i < 5; i++)
        {
            await RecordAndCommit(Inbox("m-" + i), guard.Token);
        }

        Time.Advance(TimeSpan.FromDays(1));

        Assert.Equal(3, await Retention.DeleteInboxAsync(Hour, 3, guard.Token));
        Assert.Equal(2, await Retention.DeleteInboxAsync(Hour, 3, guard.Token));
    }

    /// <summary>A replayed or discarded record past the age is deleted. The age counts from the resolution, not from the quarantine.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_resolved_quarantine_record_past_the_age_is_deleted()
    {
        using var guard = new CancellationTokenSource(Guard);
        await AddQuarantine("q-replayed", "m-1", guard.Token);
        await AddQuarantine("q-discarded", "m-2", guard.Token);
        Time.Advance(TimeSpan.FromDays(10));
        await Resolve("q-replayed", QuarantineStatus.Replayed, guard.Token);
        await Resolve("q-discarded", QuarantineStatus.Discarded, guard.Token);

        Time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(0, await Retention.DeleteResolvedQuarantineAsync(Hour, 10, guard.Token));

        Time.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(2, await Retention.DeleteResolvedQuarantineAsync(Hour, 10, guard.Token));
        Assert.Null(await ReadQuarantine("q-replayed", guard.Token));
    }

    /// <summary>An active quarantine record waits for an operator however long that takes: it is never deleted.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_never_deletes_an_active_quarantine_record()
    {
        using var guard = new CancellationTokenSource(Guard);
        await AddQuarantine("q-1", "m-1", guard.Token);

        Time.Advance(TimeSpan.FromDays(400));

        Assert.Equal(0, await Retention.DeleteResolvedQuarantineAsync(Hour, 10, guard.Token));
        Assert.NotNull(await ReadQuarantine("q-1", guard.Token));
    }

    /// <summary>An expired receipt is deleted and a live one is kept.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_expired_receipt_is_deleted_and_a_live_one_is_kept()
    {
        using var guard = new CancellationTokenSource(Guard);
        await CommitReceipt("short", TimeSpan.FromMinutes(10), guard.Token);
        await CommitReceipt("long", TimeSpan.FromDays(1), guard.Token);

        Time.Advance(TimeSpan.FromMinutes(11));

        Assert.Equal(1, await Retention.DeleteExpiredReceiptsAsync(10, guard.Token));
        Assert.Equal(0, await Retention.DeleteExpiredReceiptsAsync(10, guard.Token));
        Assert.Equal(ReceiptOutcome.Replay, await ClaimReceipt("long", guard.Token));
        Assert.Equal(ReceiptOutcome.Claimed, await ClaimReceipt("short", guard.Token));
    }

    /// <summary>One call deletes at most the number asked for.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_receipt_delete_stops_at_the_row_limit()
    {
        using var guard = new CancellationTokenSource(Guard);
        for (var i = 0; i < 4; i++)
        {
            await CommitReceipt("k-" + i, TimeSpan.FromMinutes(1), guard.Token);
        }

        Time.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal(3, await Retention.DeleteExpiredReceiptsAsync(3, guard.Token));
        Assert.Equal(1, await Retention.DeleteExpiredReceiptsAsync(3, guard.Token));
    }

    /// <summary>
    /// Instances that delete at once never delete a row twice and never fail: together they delete every row exactly once. The sum of
    /// the counts is the check, because a row counted by two callers would push it over the number of rows.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_concurrent_deleters_delete_every_row_exactly_once()
    {
        using var guard = new CancellationTokenSource(Guard);
        await StageAndSend(Enumerable.Range(0, 120).Select(_ => Message()).ToArray(), guard.Token);
        Time.Advance(TimeSpan.FromDays(1));

        async Task<int> DrainAsync()
        {
            var total = 0;
            int batch;
            do
            {
                batch = await Retention.DeleteSentOutboxAsync(Hour, 25, guard.Token);
                total += batch;
            }
            while (batch > 0);

            return total;
        }

        var counts = await Task.WhenAll(DrainAsync(), DrainAsync(), DrainAsync());

        Assert.Equal(120, counts.Sum());
    }

    /// <summary>A non-positive age or row limit is a programming error, refused before anything is deleted.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Retention_refuses_a_non_positive_age_or_row_limit()
    {
        using var guard = new CancellationTokenSource(Guard);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await Retention.DeleteSentOutboxAsync(TimeSpan.Zero, 10, guard.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await Retention.DeleteInboxAsync(TimeSpan.FromSeconds(-1), 10, guard.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await Retention.DeleteResolvedQuarantineAsync(TimeSpan.Zero, 10, guard.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await Retention.DeleteSentOutboxAsync(Hour, 0, guard.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await Retention.DeleteExpiredReceiptsAsync(0, guard.Token));
    }

    /// <summary>An empty outbox has no backlog.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Backlog_of_an_empty_outbox_is_zero_with_no_oldest_row()
    {
        using var guard = new CancellationTokenSource(Guard);

        var backlog = await Backlog.GetOutboxBacklogAsync(guard.Token);

        Assert.Equal(0, backlog.Pending);
        Assert.Null(backlog.OldestDueAt);
    }

    /// <summary>The backlog counts committed unsent due rows, claimed or not, and reports the earliest due time; sent rows leave it.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Backlog_counts_unsent_due_rows_and_reports_the_oldest_due_time()
    {
        using var guard = new CancellationTokenSource(Guard);
        var first = Time.GetUtcNow();
        await StageAndCommit(Message(shard: 0, dueAt: first), guard.Token);
        Time.Advance(TimeSpan.FromMinutes(5));
        await StageAndCommit(Message(shard: 1, dueAt: Time.GetUtcNow()), guard.Token);
        await Store.ClaimOutboxAsync(new OutboxClaim(1, "relay-a", 1, 10, TimeSpan.FromSeconds(30)), guard.Token);

        var backlog = await Backlog.GetOutboxBacklogAsync(guard.Token);

        Assert.Equal(2, backlog.Pending);
        Assert.Equal(first, backlog.OldestDueAt);

        var sent = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromSeconds(30)), guard.Token);
        await Store.MarkSentAsync(sent, 1, guard.Token);

        var after = await Backlog.GetOutboxBacklogAsync(guard.Token);
        Assert.Equal(1, after.Pending);
        Assert.Equal(Time.GetUtcNow(), after.OldestDueAt);
    }

    /// <summary>A row scheduled for later is not late, so it is not in the backlog until it is due.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Backlog_ignores_rows_that_are_not_due_yet()
    {
        using var guard = new CancellationTokenSource(Guard);
        await StageAndCommit(Message(dueAt: Time.GetUtcNow() + TimeSpan.FromHours(2)), guard.Token);

        Assert.Equal(0, (await Backlog.GetOutboxBacklogAsync(guard.Token)).Pending);

        Time.Advance(TimeSpan.FromHours(3));
        var backlog = await Backlog.GetOutboxBacklogAsync(guard.Token);
        Assert.Equal(1, backlog.Pending);
        Assert.Equal(Time.GetUtcNow() - TimeSpan.FromHours(1), backlog.OldestDueAt);
    }

    /// <summary>A transaction that has not committed adds nothing to the backlog.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Backlog_ignores_rows_of_an_open_transaction()
    {
        using var guard = new CancellationTokenSource(Guard);
        await using var open = await Store.BeginTransactionAsync(guard.Token);
        await open.StageAsync(Message(), guard.Token);

        Assert.Equal(0, (await Backlog.GetOutboxBacklogAsync(guard.Token)).Pending);
    }

    private async Task StageAndCommit(OutboxMessage message, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        await tx.StageAsync(message, ct);
        await tx.CommitAsync(ct);
    }

    // Stages the rows on shard 0 and sends them through the same calls a relay makes: claim, then mark sent under the claim's fence.
    private async Task StageAndSend(OutboxMessage[] messages, CancellationToken ct)
    {
        foreach (var rows in messages.Chunk(Math.Min(messages.Length, MaxRowsPerTransaction)))
        {
            await using var tx = await Store.BeginTransactionAsync(ct);
            foreach (var message in rows)
            {
                await tx.StageAsync(message, ct);
            }

            await tx.CommitAsync(ct);
        }

        await Send(ct);
    }

    private async Task Send(CancellationToken ct)
    {
        var claimed = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 1000, TimeSpan.FromSeconds(30)), ct);
        var marked = await Store.MarkSentAsync(claimed, 1, ct);
        Assert.Equal(claimed.Count, marked);
    }

    private async Task<InboxOutcome> RecordAndCommit(InboxEntry entry, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        var outcome = await tx.RecordInboxAsync(entry, ct);
        await tx.CommitAsync(ct);
        return outcome;
    }

    private static IQuarantineTransaction Quarantine(IStoreTransaction tx)
    {
        if (tx is not IQuarantineTransaction quarantine)
        {
            Assert.Skip($"{tx.GetType().Name} does not implement IQuarantineTransaction, so there is no quarantine to retain.");
            throw new InvalidOperationException("Unreachable: Assert.Skip throws.");
        }

        return quarantine;
    }

    private async Task AddQuarantine(string id, string messageId, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        await Quarantine(tx).AddQuarantineAsync(
            new QuarantineEntry { QuarantineId = id, Consumer = "inventory", MessageId = messageId, Reason = "NoHandler", Envelope = new byte[] { 1 }, Payload = new byte[] { 2 } }, ct);
        await tx.CommitAsync(ct);
    }

    private async Task Resolve(string id, QuarantineStatus status, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        Assert.True(await Quarantine(tx).ResolveQuarantineAsync(id, status, "operator", null, ct));
        await tx.CommitAsync(ct);
    }

    private async Task<QuarantineRecord?> ReadQuarantine(string id, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        return await Quarantine(tx).GetQuarantineAsync(id, ct);
    }

    private async Task CommitReceipt(string key, TimeSpan retention, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        var receipts = Receipts(tx);
        var receiptKey = new ReceiptKey(null, "place-order", key);
        Assert.Equal(ReceiptOutcome.Claimed, (await receipts.ClaimReceiptAsync(receiptKey, [1], retention, ct)).Outcome);
        await receipts.CompleteReceiptAsync(receiptKey, [2], ct);
        await tx.CommitAsync(ct);
    }

    private async Task<ReceiptOutcome> ClaimReceipt(string key, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        var receipts = Receipts(tx);
        var receiptKey = new ReceiptKey(null, "place-order", key);
        var outcome = (await receipts.ClaimReceiptAsync(receiptKey, [1], TimeSpan.FromDays(1), ct)).Outcome;
        if (outcome == ReceiptOutcome.Claimed)
        {
            await receipts.CompleteReceiptAsync(receiptKey, [2], ct);
            await tx.CommitAsync(ct);
        }

        return outcome;
    }

    private static IReceiptTransaction Receipts(IStoreTransaction tx)
    {
        if (tx is not IReceiptTransaction receipts)
        {
            Assert.Skip($"{tx.GetType().Name} does not implement IReceiptTransaction, so there are no receipts to retain.");
            throw new InvalidOperationException("Unreachable: Assert.Skip throws.");
        }

        return receipts;
    }

    private static InboxEntry Inbox(string messageId) => new(null, "inventory", messageId, new byte[] { 1, 2, 3 });

    private static OutboxMessage Message(int shard = 0, DateTimeOffset? dueAt = null) => new()
    {
        MessageId = "m-" + Guid.NewGuid().ToString("N"),
        MessageType = "OrderPlaced",
        ContractVersion = 1,
        Destination = "orders",
        Shard = shard,
        Envelope = new byte[] { 1, 2, 3 },
        Payload = new byte[] { 4, 5, 6 },
        PayloadHash = new byte[] { 7, 8, 9 },
        DueAt = dueAt ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
    };
}
