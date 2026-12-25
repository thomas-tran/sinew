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
/// Conformance cases for a message store: the outbox (CK-S01 to CK-S04, commit order CK-S19, cancel CK-S11, settling CK-S24 and
/// CK-S25), the inbox (CK-S05, CK-S06, CK-S22, CK-S23), sagas (CK-S09, CK-S10) and leases (CK-S18). Derive a test class and
/// implement <see cref="CreateStoreAsync"/>. The store must take its time from the supplied <see cref="FakeTimeProvider"/>, so the
/// kit controls lease expiry, claim expiry and due times.
/// </summary>
/// <remarks>
/// Idempotency receipts, quarantine, retention with the outbox backlog, and recurring schedules have kits of their own
/// (<see cref="ReceiptStoreConformanceTests"/>, <see cref="QuarantineStoreConformanceTests"/>,
/// <see cref="RetentionStoreConformanceTests"/>, <see cref="RecurringStoreConformanceTests"/>). Not covered yet: offset checkpoints,
/// tenant isolation beyond the cancel and settle cases (CK-S13), CDC, transaction limits and bulk dedupe (CK-S17).
/// </remarks>
public abstract class StoreConformanceTests : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    /// <summary>The clock the store under test reads.</summary>
    protected FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));

    /// <summary>The store under test, empty at the start of every case.</summary>
    protected IMessageStore Store => _store ?? throw new InvalidOperationException("The store is created in InitializeAsync.");

    /// <summary>
    /// The most outbox rows the store takes in one transaction. Default unlimited. A store with a limit (a transactional batch of
    /// Azure Cosmos DB holds 100 operations) returns it, and cases that need more rows stage them in several transactions.
    /// </summary>
    protected virtual int MaxRowsPerTransaction => int.MaxValue;

    private IMessageStore? _store;

    /// <summary>Creates an empty store that reads <paramref name="time"/>. Cases run one at a time and may share a database if it is emptied here.</summary>
    /// <param name="time">The clock.</param>
    /// <param name="ct">Cancels creation.</param>
    /// <returns>The store.</returns>
    protected abstract ValueTask<IMessageStore> CreateStoreAsync(FakeTimeProvider time, CancellationToken ct);

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        _store = await CreateStoreAsync(Time, CancellationToken.None);
    }

    /// <inheritdoc />
    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return default;
    }

    /// <summary>CK-S01: rows staged in a committed transaction can be claimed.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S01_committed_outbox_rows_are_claimable_with_their_content()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message(shard: 0, payload: [9, 8, 7]);
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            await tx.StageAsync(message, guard.Token);
            await tx.CommitAsync(guard.Token);
        }

        var claimed = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromSeconds(30)), guard.Token);

        var row = Assert.Single(claimed);
        Assert.Equal(message.MessageId, row.Message.MessageId);
        Assert.Equal(message.Payload, row.Message.Payload);
        Assert.Equal(message.Envelope, row.Message.Envelope);
        Assert.Equal(message.PayloadHash, row.Message.PayloadHash);
        Assert.Equal(message.Destination, row.Message.Destination);
        Assert.Equal(message.OrderingKey, row.Message.OrderingKey);
        Assert.Equal(0, row.Attempts);
    }

    /// <summary>CK-S01: a transaction that is not committed leaves no outbox row, inbox record or saga.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S01_uncommitted_transaction_leaves_nothing_behind()
    {
        using var guard = new CancellationTokenSource(Guard);
        var inbox = new InboxEntry(null, "inventory", NewId(), new byte[] { 1 });
        var saga = Saga("order-1");
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            await tx.StageAsync(Message(0), guard.Token);
            await tx.RecordInboxAsync(inbox, guard.Token);
            await tx.InsertSagaAsync(saga, guard.Token);
        }

        var claimed = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromSeconds(30)), guard.Token);
        await using var check = await Store.BeginTransactionAsync(guard.Token);
        Assert.Empty(claimed);
        Assert.Equal(InboxOutcome.Recorded, await check.RecordInboxAsync(inbox, guard.Token));
        Assert.Null(await check.LoadSagaAsync(saga.Key, guard.Token));
    }

    /// <summary>CK-S02: claims come back in sequence order, only for the requested shard.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S02_claim_returns_rows_of_one_shard_in_staging_order()
    {
        using var guard = new CancellationTokenSource(Guard);
        var ids = new List<string>();
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            for (var i = 0; i < 5; i++)
            {
                var message = Message(shard: 0);
                ids.Add(message.MessageId);
                await tx.StageAsync(message, guard.Token);
                await tx.StageAsync(Message(shard: 1), guard.Token);
            }

            await tx.CommitAsync(guard.Token);
        }

        var claimed = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 100, TimeSpan.FromSeconds(30)), guard.Token);

        Assert.Equal(ids, claimed.Select(c => c.Message.MessageId));
        Assert.Equal(claimed.Select(c => c.Sequence).OrderBy(s => s), claimed.Select(c => c.Sequence));
    }

    /// <summary>
    /// CK-S19: when two transactions commit in the opposite order to the one in which they staged, both rows are claimed in
    /// commit order. Sequence order is commit order, so a consumer never sees a row whose transaction committed later first.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S19_rows_of_transactions_that_commit_out_of_staging_order_are_claimed_in_commit_order()
    {
        using var guard = new CancellationTokenSource(Guard);
        var first = Message(shard: 0);
        var second = Message(shard: 0);
        await using var stagedFirst = await Store.BeginTransactionAsync(guard.Token);
        await using var stagedSecond = await Store.BeginTransactionAsync(guard.Token);
        await stagedFirst.StageAsync(first, guard.Token);
        await stagedSecond.StageAsync(second, guard.Token);

        await stagedSecond.CommitAsync(guard.Token);
        await stagedFirst.CommitAsync(guard.Token);
        var claimed = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromSeconds(30)), guard.Token);

        Assert.Equal([second.MessageId, first.MessageId], claimed.Select(c => c.Message.MessageId));
        Assert.True(claimed[0].Sequence < claimed[1].Sequence);
    }

    /// <summary>
    /// CK-S19: a later claim never returns a row with a lower sequence than a row an earlier claim returned, even when the
    /// transaction that staged first commits after the relay has already claimed the other row.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S19_sequence_never_goes_backwards_between_claims_when_an_earlier_stager_commits_late()
    {
        using var guard = new CancellationTokenSource(Guard);
        var first = Message(shard: 0);
        var second = Message(shard: 0);
        await using var stagedFirst = await Store.BeginTransactionAsync(guard.Token);
        await using var stagedSecond = await Store.BeginTransactionAsync(guard.Token);
        await stagedFirst.StageAsync(first, guard.Token);
        await stagedSecond.StageAsync(second, guard.Token);
        await stagedSecond.CommitAsync(guard.Token);
        var firstClaim = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromSeconds(30)), guard.Token);

        await stagedFirst.CommitAsync(guard.Token);
        var secondClaim = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromSeconds(30)), guard.Token);

        var sequences = firstClaim.Concat(secondClaim).Select(c => c.Sequence).ToList();
        Assert.Equal(2, sequences.Count);
        Assert.True(sequences[0] < sequences[1], $"Sequence went backwards between claims: {sequences[0]} then {sequences[1]}.");
    }

    /// <summary>CK-S19: a transaction that rolls back after another staged behind it does not hold back or reorder the other row.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S19_rolled_back_stager_does_not_block_rows_staged_after_it()
    {
        using var guard = new CancellationTokenSource(Guard);
        var kept = Message(shard: 0);
        await using (var abandoned = await Store.BeginTransactionAsync(guard.Token))
        {
            await abandoned.StageAsync(Message(shard: 0), guard.Token);
            await Commit(tx => tx.StageAsync(kept, guard.Token), guard.Token);
        }

        var claimed = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromSeconds(30)), guard.Token);

        Assert.Equal(kept.MessageId, Assert.Single(claimed).Message.MessageId);
    }

    /// <summary>CK-S02: a row is not claimed before its due time.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S02_claim_skips_rows_that_are_not_due_yet()
    {
        using var guard = new CancellationTokenSource(Guard);
        var later = Message(0) with { DueAt = Time.GetUtcNow().AddMinutes(10) };
        await Commit(tx => tx.StageAsync(later, guard.Token), guard.Token);

        var early = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromSeconds(30)), guard.Token);
        Time.Advance(TimeSpan.FromMinutes(10));
        var due = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromSeconds(30)), guard.Token);

        Assert.Empty(early);
        Assert.Equal(later.MessageId, Assert.Single(due).Message.MessageId);
    }

    /// <summary>CK-S02: concurrent claimers never claim the same row, and together claim every row.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S02_concurrent_claimers_never_claim_the_same_row()
    {
        using var guard = new CancellationTokenSource(Guard);
        var expected = new HashSet<string>();
        foreach (var rows in Enumerable.Range(0, 120).Select(_ => Message(0)).Chunk(Math.Min(120, MaxRowsPerTransaction)))
        {
            await using var tx = await Store.BeginTransactionAsync(guard.Token);
            foreach (var message in rows)
            {
                expected.Add(message.MessageId);
                await tx.StageAsync(message, guard.Token);
            }

            await tx.CommitAsync(guard.Token);
        }

        var claimers = Enumerable.Range(0, 8).Select(n => Task.Run(async () =>
        {
            var mine = new List<string>();
            while (true)
            {
                var batch = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-" + n, 1, 7, TimeSpan.FromMinutes(5)), guard.Token);
                if (batch.Count == 0)
                {
                    return mine;
                }

                mine.AddRange(batch.Select(b => b.Message.MessageId));
            }
        }, guard.Token)).ToArray();
        var results = await Task.WhenAll(claimers);

        var all = results.SelectMany(r => r).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());

        // Reported separately so a failure says whether rows were lost or claimed twice, and how many each claimer got. A claim made
        // after the claimers stopped tells the two causes of a lost row apart: a row it returns was free but skipped by every claimer;
        // a row it does not return was claimed by a call that did not return it.
        var missing = expected.Except(all).ToList();
        if (missing.Count > 0)
        {
            var late = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-late", 1, expected.Count, TimeSpan.FromMinutes(5)), guard.Token);
            var skipped = late.Count(row => missing.Contains(row.Message.MessageId));
            Assert.Fail(
                $"{missing.Count} of {expected.Count} rows were never claimed. Rows per claimer: {string.Join(", ", results.Select(r => r.Count))}. "
                + $"A claim after the claimers stopped returned {skipped} of them (free but skipped); {missing.Count - skipped} stayed claimed without being returned.");
        }
        Assert.Equal(expected, all.ToHashSet());
    }

    /// <summary>CK-S03: a claim that is never marked expires, and the same row, with the same ID, can be claimed again.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S03_unmarked_claim_expires_and_the_same_message_id_is_claimed_again()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message(0);
        await Commit(tx => tx.StageAsync(message, guard.Token), guard.Token);
        var ttl = TimeSpan.FromSeconds(30);
        var first = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, ttl), guard.Token);

        var during = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, ttl), guard.Token);
        Time.Advance(ttl + TimeSpan.FromSeconds(1));
        var after = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, ttl), guard.Token);

        Assert.Single(first);
        Assert.Empty(during);
        Assert.Equal(message.MessageId, Assert.Single(after).Message.MessageId);
    }

    /// <summary>CK-S04: a new owner with a larger fence adopts rows an older fence still holds, without waiting for the claim to expire.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S04_newer_fence_adopts_rows_claimed_under_an_older_fence_at_once()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message(0);
        await Commit(tx => tx.StageAsync(message, guard.Token), guard.Token);
        await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromMinutes(5)), guard.Token);

        var adopted = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-b", 2, 10, TimeSpan.FromMinutes(5)), guard.Token);

        Assert.Equal(message.MessageId, Assert.Single(adopted).Message.MessageId);
    }

    /// <summary>CK-S02: a worker holding a stale fence cannot mark rows a newer owner adopted; the newer owner can.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S02_stale_fence_cannot_mark_adopted_rows_sent()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message(0);
        await Commit(tx => tx.StageAsync(message, guard.Token), guard.Token);
        var first = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromMinutes(5)), guard.Token);
        var adopted = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-b", 2, 10, TimeSpan.FromMinutes(5)), guard.Token);

        var stale = await Store.MarkSentAsync(first, 1, guard.Token);
        var current = await Store.MarkSentAsync(adopted, 2, guard.Token);
        var again = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-c", 3, 10, TimeSpan.FromMinutes(5)), guard.Token);

        Assert.Equal(0, stale);
        Assert.Equal(1, current);
        Assert.Empty(again);
    }

    /// <summary>A released row is claimable at once and counts the failed attempt.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Release_makes_rows_claimable_at_once_and_counts_the_attempt()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message(0);
        await Commit(tx => tx.StageAsync(message, guard.Token), guard.Token);
        var claimed = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromMinutes(5)), guard.Token);

        var released = await Store.ReleaseOutboxAsync(claimed, 1, "broker unavailable", guard.Token);
        var again = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromMinutes(5)), guard.Token);

        Assert.Equal(1, released);
        var row = Assert.Single(again);
        Assert.Equal(1, row.Attempts);
    }

    /// <summary>CK-S11: cancelling a staged message before it is claimed means it is never sent.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S11_cancelling_a_staged_message_before_it_is_claimed_removes_it()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message(0) with { DueAt = Time.GetUtcNow().AddHours(1) };
        await Commit(tx => tx.StageAsync(message, guard.Token), guard.Token);
        bool cancelled = false;

        await Commit(async tx => cancelled = await tx.CancelStagedAsync(message.MessageId, null, guard.Token), guard.Token);
        Time.Advance(TimeSpan.FromHours(2));
        var claimed = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromMinutes(5)), guard.Token);

        Assert.True(cancelled);
        Assert.Empty(claimed);
    }

    /// <summary>CK-S11: a message that is already claimed cannot be cancelled, and unknown ids are ignored.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S11_cancel_after_claim_or_for_an_unknown_id_removes_nothing()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message(0);
        await Commit(tx => tx.StageAsync(message, guard.Token), guard.Token);
        await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromMinutes(5)), guard.Token);
        bool claimedCancel = true;
        bool unknownCancel = true;

        await Commit(async tx =>
        {
            claimedCancel = await tx.CancelStagedAsync(message.MessageId, null, guard.Token);
            unknownCancel = await tx.CancelStagedAsync(NewId(), null, guard.Token);
        }, guard.Token);

        Assert.False(claimedCancel);
        Assert.False(unknownCancel);
    }

    /// <summary>
    /// CK-S11: a cancel that returned <see langword="true"/> is exact. While the cancelling transaction is open, no claim can take the
    /// row, so the message cannot be sent after the caller was told it was cancelled.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S11_a_row_cancelled_by_an_open_transaction_cannot_be_claimed()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message(0);
        await Commit(tx => tx.StageAsync(message, guard.Token), guard.Token);

        await using var cancelling = await Store.BeginTransactionAsync(guard.Token);
        var cancelled = await cancelling.CancelStagedAsync(message.MessageId, null, guard.Token);
        var whileOpen = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromMinutes(5)), guard.Token);
        await cancelling.CommitAsync(guard.Token);
        var afterCommit = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromMinutes(5)), guard.Token);

        Assert.True(cancelled);
        Assert.Empty(whileOpen);
        Assert.Empty(afterCommit);
    }

    /// <summary>CK-S11: a cancel that is rolled back leaves the message claimable, so cancelling and then failing the business step loses nothing.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S11_a_rolled_back_cancel_leaves_the_row_claimable()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message(0);
        await Commit(tx => tx.StageAsync(message, guard.Token), guard.Token);

        await using (var cancelling = await Store.BeginTransactionAsync(guard.Token))
        {
            Assert.True(await cancelling.CancelStagedAsync(message.MessageId, null, guard.Token));
        }

        var claimed = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromMinutes(5)), guard.Token);

        Assert.Equal(message.MessageId, Assert.Single(claimed).Message.MessageId);
    }

    /// <summary>CK-S11: a cancel only matches rows of its own tenant.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S11_cancel_is_scoped_by_tenant()
    {
        using var guard = new CancellationTokenSource(Guard);
        var message = Message(0) with { Tenant = "seller-1" };
        await Commit(tx => tx.StageAsync(message, guard.Token), guard.Token);
        var otherTenant = true;
        var ownTenant = false;

        await Commit(async tx =>
        {
            otherTenant = await tx.CancelStagedAsync(message.MessageId, "seller-2", guard.Token);
            ownTenant = await tx.CancelStagedAsync(message.MessageId, "seller-1", guard.Token);
        }, guard.Token);

        Assert.False(otherTenant);
        Assert.True(ownTenant);
    }

    /// <summary>CK-S05: concurrent duplicate deliveries yield exactly one first-time record.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S05_concurrent_duplicates_record_once()
    {
        using var guard = new CancellationTokenSource(Guard);
        var entry = new InboxEntry("t1", "inventory", NewId(), new byte[] { 1, 2, 3 });

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(async () =>
        {
            await using var tx = await Store.BeginTransactionAsync(guard.Token);
            var outcome = await tx.RecordInboxAsync(entry, guard.Token);
            await tx.CommitAsync(guard.Token);
            return outcome;
        }, guard.Token)));

        Assert.Equal(1, outcomes.Count(o => o == InboxOutcome.Recorded));
        Assert.Equal(9, outcomes.Count(o => o == InboxOutcome.Duplicate));
    }

    /// <summary>CK-S05: a record whose transaction rolled back does not make the message a duplicate.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S05_rolled_back_record_does_not_count_as_a_duplicate()
    {
        using var guard = new CancellationTokenSource(Guard);
        var entry = new InboxEntry(null, "inventory", NewId(), new byte[] { 1 });
        await using (var first = await Store.BeginTransactionAsync(guard.Token))
        {
            await first.RecordInboxAsync(entry, guard.Token);
        }

        await using var second = await Store.BeginTransactionAsync(guard.Token);

        Assert.Equal(InboxOutcome.Recorded, await second.RecordInboxAsync(entry, guard.Token));
    }

    /// <summary>CK-S06: the same ID with a different payload is an ID conflict; the same payload is a duplicate.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S06_same_id_with_a_different_payload_is_an_id_conflict()
    {
        using var guard = new CancellationTokenSource(Guard);
        var id = NewId();
        await Commit(async tx => await tx.RecordInboxAsync(new InboxEntry(null, "inventory", id, new byte[] { 1 }), guard.Token), guard.Token);
        InboxOutcome same = default;
        InboxOutcome different = default;

        await Commit(async tx =>
        {
            same = await tx.RecordInboxAsync(new InboxEntry(null, "inventory", id, new byte[] { 1 }), guard.Token);
            different = await tx.RecordInboxAsync(new InboxEntry(null, "inventory", id, new byte[] { 2 }), guard.Token);
        }, guard.Token);

        Assert.Equal(InboxOutcome.Duplicate, same);
        Assert.Equal(InboxOutcome.IdConflict, different);
    }

    /// <summary>CK-S22: an entry that allows replacing a changed payload replaces the stored hash, so the new payload is then a duplicate and the old one is a conflict.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S22_an_entry_may_replace_the_stored_hash_of_a_reused_id()
    {
        using var guard = new CancellationTokenSource(Guard);
        var id = NewId();
        await Commit(async tx => await tx.RecordInboxAsync(new InboxEntry(null, "inventory", id, new byte[] { 1 }), guard.Token), guard.Token);
        InboxOutcome replaced = default;
        InboxOutcome unchanged = default;
        InboxOutcome refused = default;

        await Commit(async tx =>
        {
            refused = await tx.RecordInboxAsync(new InboxEntry(null, "inventory", id, new byte[] { 2 }), guard.Token);
            replaced = await tx.RecordInboxAsync(new InboxEntry(null, "inventory", id, new byte[] { 2 }, ReplaceOnConflict: true), guard.Token);
            unchanged = await tx.RecordInboxAsync(new InboxEntry(null, "inventory", id, new byte[] { 2 }), guard.Token);
        }, guard.Token);
        InboxOutcome later = default;
        InboxOutcome old = default;
        await Commit(async tx =>
        {
            later = await tx.RecordInboxAsync(new InboxEntry(null, "inventory", id, new byte[] { 2 }), guard.Token);
            old = await tx.RecordInboxAsync(new InboxEntry(null, "inventory", id, new byte[] { 1 }), guard.Token);
        }, guard.Token);

        Assert.Equal(InboxOutcome.IdConflict, refused);
        Assert.Equal(InboxOutcome.Replaced, replaced);
        Assert.Equal(InboxOutcome.Duplicate, unchanged);
        Assert.Equal(InboxOutcome.Duplicate, later);
        Assert.Equal(InboxOutcome.IdConflict, old);
    }

    /// <summary>CK-S23: a replacement that rolls back leaves the stored hash as it was.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S23_a_rolled_back_replacement_keeps_the_old_hash()
    {
        using var guard = new CancellationTokenSource(Guard);
        var id = NewId();
        await Commit(async tx => await tx.RecordInboxAsync(new InboxEntry(null, "inventory", id, new byte[] { 1 }), guard.Token), guard.Token);
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            Assert.Equal(InboxOutcome.Replaced, await tx.RecordInboxAsync(new InboxEntry(null, "inventory", id, new byte[] { 2 }, ReplaceOnConflict: true), guard.Token));
        }

        InboxOutcome after = default;
        await Commit(async tx => after = await tx.RecordInboxAsync(new InboxEntry(null, "inventory", id, new byte[] { 1 }), guard.Token), guard.Token);

        Assert.Equal(InboxOutcome.Duplicate, after);
    }

    /// <summary>The inbox is per consumer and per tenant: other consumers and tenants handle the same ID once each.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Inbox_is_scoped_by_consumer_and_tenant()
    {
        using var guard = new CancellationTokenSource(Guard);
        var id = NewId();
        await Commit(async tx => await tx.RecordInboxAsync(new InboxEntry("t1", "inventory", id, new byte[] { 1 }), guard.Token), guard.Token);
        InboxOutcome otherConsumer = default;
        InboxOutcome otherTenant = default;

        await Commit(async tx =>
        {
            otherConsumer = await tx.RecordInboxAsync(new InboxEntry("t1", "payments", id, new byte[] { 1 }), guard.Token);
            otherTenant = await tx.RecordInboxAsync(new InboxEntry("t2", "inventory", id, new byte[] { 1 }), guard.Token);
        }, guard.Token);

        Assert.Equal(InboxOutcome.Recorded, otherConsumer);
        Assert.Equal(InboxOutcome.Recorded, otherTenant);
    }

    /// <summary>CK-S09: a second insert of the same saga key conflicts.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S09_second_insert_of_the_same_saga_key_conflicts()
    {
        using var guard = new CancellationTokenSource(Guard);
        var saga = Saga("order-1");
        await Commit(tx => tx.InsertSagaAsync(saga, guard.Token), guard.Token);

        await Assert.ThrowsAsync<SagaConflictException>(() => Commit(tx => tx.InsertSagaAsync(saga with { Id = Guid.NewGuid() }, guard.Token), guard.Token));
    }

    /// <summary>CK-S09: an update raises the version by one; an update from a stale version conflicts.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S09_update_increments_the_version_and_a_stale_update_conflicts()
    {
        using var guard = new CancellationTokenSource(Guard);
        var saga = Saga("order-1");
        await Commit(tx => tx.InsertSagaAsync(saga, guard.Token), guard.Token);
        await Commit(tx => tx.UpdateSagaAsync(saga with { State = new byte[] { 2 } }, 0, guard.Token), guard.Token);

        await Assert.ThrowsAsync<SagaConflictException>(() => Commit(tx => tx.UpdateSagaAsync(saga with { State = new byte[] { 3 } }, 0, guard.Token), guard.Token));

        await using var tx = await Store.BeginTransactionAsync(guard.Token);
        var loaded = await tx.LoadSagaAsync(saga.Key, guard.Token);
        Assert.Equal(1, loaded!.Version);
        Assert.Equal(new byte[] { 2 }, loaded.State);
    }

    /// <summary>CK-S09: two transactions that loaded the same version cannot both commit an update; the loser sees a conflict.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S09_concurrent_updates_of_one_version_let_exactly_one_commit()
    {
        using var guard = new CancellationTokenSource(Guard);
        var saga = Saga("order-1");
        await Commit(tx => tx.InsertSagaAsync(saga, guard.Token), guard.Token);

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(n => Task.Run(async () =>
        {
            try
            {
                await Commit(tx => tx.UpdateSagaAsync(saga with { State = new byte[] { (byte)(10 + n) } }, 0, guard.Token), guard.Token);
                return true;
            }
            catch (SagaConflictException)
            {
                return false;
            }
        }, guard.Token)));

        Assert.Equal(1, results.Count(r => r));
        await using var check = await Store.BeginTransactionAsync(guard.Token);
        Assert.Equal(1, (await check.LoadSagaAsync(saga.Key, guard.Token))!.Version);
    }

    /// <summary>
    /// Message IDs are opaque strings of up to 128 characters, compared exactly: a store keeps them unchanged in the outbox, the inbox and
    /// the saga record, and treats IDs that differ only by case as different IDs.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S20_string_message_ids_round_trip_exactly_and_are_case_sensitive()
    {
        using var guard = new CancellationTokenSource(Guard);
        var ids = new[] { "ORD-2026/12#05:ä-1", "order-1", "ORDER-1", new string('x', 128), "日本-1", "with space" };
        var messages = ids.Select((id, i) => Message(shard: 0, id: id)).ToArray();
        await Commit(async tx =>
        {
            foreach (var message in messages)
            {
                await tx.StageAsync(message, guard.Token);
            }

            foreach (var id in ids)
            {
                Assert.Equal(InboxOutcome.Recorded, await tx.RecordInboxAsync(new InboxEntry(null, "inventory", id, new byte[] { 1 }), guard.Token));
            }
        }, guard.Token);
        await Commit(tx => tx.InsertSagaAsync(Saga("order-1") with { RecentMessageIds = ids, TimeoutId = ids[0] }, guard.Token), guard.Token);

        var claimed = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 100, TimeSpan.FromSeconds(30)), guard.Token);
        var marked = await Store.MarkSentAsync(claimed, 1, guard.Token);
        await using var check = await Store.BeginTransactionAsync(guard.Token);
        var duplicate = await check.RecordInboxAsync(new InboxEntry(null, "inventory", "ORDER-1", new byte[] { 1 }), guard.Token);
        var saga = await check.LoadSagaAsync(new SagaKey(null, "checkout", "order-1"), guard.Token);

        Assert.Equal(ids, claimed.Select(c => c.Message.MessageId));
        Assert.Equal(ids.Length, marked);
        Assert.Equal(InboxOutcome.Duplicate, duplicate);
        Assert.Equal(ids, saga!.RecentMessageIds);
        Assert.Equal(ids[0], saga.TimeoutId);
    }

    /// <summary>A staged message is cancelled by its exact ID: another ID that differs only by case is not touched.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S20_cancel_uses_the_exact_string_id()
    {
        using var guard = new CancellationTokenSource(Guard);
        await Commit(async tx =>
        {
            await tx.StageAsync(Message(shard: 0, id: "Order-1"), guard.Token);
            await tx.StageAsync(Message(shard: 0, id: "order-1"), guard.Token);
        }, guard.Token);
        var cancelled = false;

        await Commit(async tx => cancelled = await tx.CancelStagedAsync("order-1", null, guard.Token), guard.Token);

        var claimed = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromSeconds(30)), guard.Token);
        Assert.True(cancelled);
        Assert.Equal("Order-1", Assert.Single(claimed).Message.MessageId);
    }

    /// <summary>
    /// A message ID is unique in its tenant. A second message with the same ID fails at stage or commit and leaves one row; the same ID in
    /// another tenant is a different message. A caller that derives IDs from the business will meet this on a retry.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S21_a_message_id_is_unique_within_its_tenant()
    {
        using var guard = new CancellationTokenSource(Guard);
        await Commit(async tx => await tx.StageAsync(Message(shard: 0, id: "ORD-1"), guard.Token), guard.Token);

        await Assert.ThrowsAnyAsync<Exception>(() => Commit(async tx => await tx.StageAsync(Message(shard: 0, id: "ORD-1"), guard.Token), guard.Token));
        await Commit(async tx => await tx.StageAsync(Message(shard: 0, id: "ORD-1") with { Tenant = "seller-2" }, guard.Token), guard.Token);

        var claimed = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromSeconds(30)), guard.Token);
        Assert.Equal(2, claimed.Count);
        Assert.Equal(["ORD-1", "ORD-1"], claimed.Select(c => c.Message.MessageId));
        Assert.Equal([null, "seller-2"], claimed.Select(c => c.Message.Tenant).OrderBy(t => t, StringComparer.Ordinal));
    }

    /// <summary>
    /// CK-S24: settling a claimed row touches that row only. Two tenants' rows with the same message ID, claimed together under one fence,
    /// are marked and released one by one.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S24_settling_a_row_leaves_another_tenants_row_with_the_same_id()
    {
        using var guard = new CancellationTokenSource(Guard);
        await Commit(async tx => await tx.StageAsync(Message(shard: 0, id: "ORD-1"), guard.Token), guard.Token);
        await Commit(async tx => await tx.StageAsync(Message(shard: 0, id: "ORD-1") with { Tenant = "seller-2" }, guard.Token), guard.Token);
        var claimed = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromMinutes(5)), guard.Token);
        var first = claimed.Single(c => c.Message.Tenant is null);
        var second = claimed.Single(c => c.Message.Tenant == "seller-2");

        var marked = await Store.MarkSentAsync([first], 1, guard.Token);
        var released = await Store.ReleaseOutboxAsync([second], 1, "broker unavailable", guard.Token);
        var again = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromMinutes(5)), guard.Token);

        Assert.Equal(1, marked);
        Assert.Equal(1, released);
        var row = Assert.Single(again);
        Assert.Equal("seller-2", row.Message.Tenant);
        Assert.Equal(1, row.Attempts);
    }

    /// <summary>
    /// CK-S25: fences are numbered per shard, so two shards' owners can hold the same fence. Settling one shard's row leaves the other
    /// shard's row with the same message ID and fence unsent.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S25_settling_a_row_leaves_another_shards_row_with_the_same_id_and_fence()
    {
        using var guard = new CancellationTokenSource(Guard);
        await Commit(async tx => await tx.StageAsync(Message(shard: 0, id: "ORD-1"), guard.Token), guard.Token);
        await Commit(async tx => await tx.StageAsync(Message(shard: 1, id: "ORD-1") with { Tenant = "seller-2" }, guard.Token), guard.Token);
        var shard0 = await Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromMinutes(5)), guard.Token);
        var shard1 = await Store.ClaimOutboxAsync(new OutboxClaim(1, "relay-b", 1, 10, TimeSpan.FromMinutes(5)), guard.Token);

        var marked = await Store.MarkSentAsync(shard0, 1, guard.Token);
        var released = await Store.ReleaseOutboxAsync(shard1, 1, "broker unavailable", guard.Token);
        var again = await Store.ClaimOutboxAsync(new OutboxClaim(1, "relay-b", 1, 10, TimeSpan.FromMinutes(5)), guard.Token);

        Assert.Equal(1, marked);
        Assert.Equal(1, released);
        Assert.Equal("seller-2", Assert.Single(again).Message.Tenant);
    }

    /// <summary>CK-S10: a completed saga stays loadable with its state and recent message IDs intact until it is purged.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S10_completed_saga_is_a_tombstone_until_purged()
    {
        using var guard = new CancellationTokenSource(Guard);
        var recent = new[] { NewId(), NewId(), NewId() };
        var saga = Saga("order-1");
        await Commit(tx => tx.InsertSagaAsync(saga, guard.Token), guard.Token);
        var completed = saga with
        {
            Status = SagaStatus.Completed,
            State = new byte[] { 0, 255, 7 },
            RecentMessageIds = recent,
            CompletedAt = Time.GetUtcNow(),
            PurgeAfter = Time.GetUtcNow().AddDays(7),
            TimeoutId = NewId(),
            TimeoutGeneration = 3,
        };
        await Commit(tx => tx.UpdateSagaAsync(completed, 0, guard.Token), guard.Token);

        var purgedEarly = await Store.PurgeSagasAsync(100, guard.Token);
        SagaRecord? loaded;
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            loaded = await tx.LoadSagaAsync(saga.Key, guard.Token);
        }

        Time.Advance(TimeSpan.FromDays(8));
        var purged = await Store.PurgeSagasAsync(100, guard.Token);
        await using var after = await Store.BeginTransactionAsync(guard.Token);

        Assert.Equal(0, purgedEarly);
        Assert.Equal(SagaStatus.Completed, loaded!.Status);
        Assert.Equal(new byte[] { 0, 255, 7 }, loaded.State);
        Assert.Equal(recent, loaded.RecentMessageIds);
        Assert.Equal(3, loaded.TimeoutGeneration);
        Assert.Equal(completed.TimeoutId, loaded.TimeoutId);
        Assert.Equal(1, purged);
        Assert.Null(await after.LoadSagaAsync(saga.Key, guard.Token));
    }

    /// <summary>Saga keys are scoped by tenant and saga type.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Saga_keys_are_scoped_by_tenant_and_type()
    {
        using var guard = new CancellationTokenSource(Guard);
        var a = Saga("order-1");
        var otherTenant = a with { Key = a.Key with { Tenant = "seller-2" }, Id = Guid.NewGuid() };
        var otherType = a with { Key = a.Key with { SagaType = "returns" }, Id = Guid.NewGuid() };

        await Commit(async tx =>
        {
            await tx.InsertSagaAsync(a, guard.Token);
            await tx.InsertSagaAsync(otherTenant, guard.Token);
            await tx.InsertSagaAsync(otherType, guard.Token);
        }, guard.Token);

        await using var check = await Store.BeginTransactionAsync(guard.Token);
        Assert.Equal(a.Id, (await check.LoadSagaAsync(a.Key, guard.Token))!.Id);
        Assert.Equal(otherTenant.Id, (await check.LoadSagaAsync(otherTenant.Key, guard.Token))!.Id);
        Assert.Equal(otherType.Id, (await check.LoadSagaAsync(otherType.Key, guard.Token))!.Id);
    }

    /// <summary>CK-S18: acquire, contend, renew and take over after expiry, with fencing tokens that only grow.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task CK_S18_lease_lifecycle_and_fencing_tokens()
    {
        using var guard = new CancellationTokenSource(Guard);
        var leases = Store.Leases;
        var ttl = TimeSpan.FromSeconds(30);

        var a = await leases.TryAcquireAsync("relay:orders:0", "a", ttl, guard.Token);
        var contender = await leases.TryAcquireAsync("relay:orders:0", "b", ttl, guard.Token);
        Time.Advance(TimeSpan.FromSeconds(20));
        var renewed = await leases.RenewAsync(a!, ttl, guard.Token);
        Time.Advance(TimeSpan.FromSeconds(20));
        var stillHeld = await leases.TryAcquireAsync("relay:orders:0", "b", ttl, guard.Token);
        Time.Advance(TimeSpan.FromSeconds(11));
        var takeover = await leases.TryAcquireAsync("relay:orders:0", "b", ttl, guard.Token);
        var staleRenew = await leases.RenewAsync(renewed!, ttl, guard.Token);
        await leases.ReleaseAsync(takeover!, guard.Token);
        var afterRelease = await leases.TryAcquireAsync("relay:orders:0", "a", ttl, guard.Token);
        var otherResource = await leases.TryAcquireAsync("relay:orders:1", "b", ttl, guard.Token);

        Assert.NotNull(a);
        Assert.Equal(1, a.FencingToken);
        Assert.Null(contender);
        Assert.Equal(1, renewed!.FencingToken);
        Assert.Equal(a.ExpiresAt.AddSeconds(20), renewed.ExpiresAt);
        Assert.Null(stillHeld);
        Assert.Equal(2, takeover!.FencingToken);
        Assert.Null(staleRenew);
        Assert.Equal(3, afterRelease!.FencingToken);
        Assert.Equal(1, otherResource!.FencingToken);
    }

    private string NewId() => Guid.CreateVersion7(Time.GetUtcNow()).ToString("D");

    private async Task Commit(Func<IStoreTransaction, ValueTask> work, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        await work(tx);
        await tx.CommitAsync(ct);
    }

    private OutboxMessage Message(int shard, byte[]? payload = null, string? id = null) => new()
    {
        MessageId = id ?? NewId(),
        MessageType = "orders.order-placed",
        ContractVersion = 1,
        Destination = "orders",
        OrderingKey = "order-1",
        Shard = shard,
        Envelope = new byte[] { 123, 125 },
        Payload = payload ?? [1, 2, 3],
        PayloadHash = PayloadHash.Compute(payload ?? [1, 2, 3]),
        DueAt = Time.GetUtcNow(),
    };

    private static SagaRecord Saga(string correlation) => new()
    {
        Key = new SagaKey(null, "checkout", correlation),
        Id = Guid.CreateVersion7(),
        Version = 0,
        State = new byte[] { 1 },
    };
}
