using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Xunit;

namespace Sinew.Testing.Conformance;

/// <summary>
/// Conformance cases for idempotency receipts (<see cref="IReceiptTransaction"/>). Derive a test class and implement
/// <see cref="CreateStoreAsync"/>. Opt-in and separate from <see cref="StoreConformanceTests"/>: a store that has no receipts yet does not
/// have to pass these, and a store that has them must.
/// </summary>
public abstract class ReceiptStoreConformanceTests : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    private static readonly byte[] HashA = [1, 2, 3];
    private static readonly byte[] HashB = [9, 9, 9];

    /// <summary>The clock the store under test reads.</summary>
    protected FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero));

    /// <summary>The store under test, empty at the start of every case.</summary>
    protected IMessageStore Store => _store ?? throw new InvalidOperationException("The store is created in InitializeAsync.");

    private IMessageStore? _store;

    /// <summary>Creates an empty store that reads <paramref name="time"/>.</summary>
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

    private static ReceiptKey Key(string key = "k-1", string scope = "orders.place", string? tenant = null) => new(tenant, scope, key);

    private static IReceiptTransaction Receipts(IStoreTransaction tx) =>
        tx as IReceiptTransaction ?? throw new InvalidOperationException($"{tx.GetType().Name} does not implement IReceiptTransaction.");

    /// <summary>A claimed and completed receipt, once committed, replays its result for the same request.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Receipt_committed_with_a_result_replays_it_for_the_same_request()
    {
        using var guard = new CancellationTokenSource(Guard);
        byte[] result = [7, 7, 7];
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            var first = await Receipts(tx).ClaimReceiptAsync(Key(), HashA, Retention, guard.Token);
            await Receipts(tx).CompleteReceiptAsync(Key(), result, guard.Token);
            await tx.CommitAsync(guard.Token);
            Assert.Equal(ReceiptOutcome.Claimed, first.Outcome);
        }

        await using var again = await Store.BeginTransactionAsync(guard.Token);
        var repeat = await Receipts(again).ClaimReceiptAsync(Key(), HashA, Retention, guard.Token);

        Assert.Equal(ReceiptOutcome.Replay, repeat.Outcome);
        Assert.Equal(result, repeat.Result!.Value.ToArray());
    }

    /// <summary>The same key with a different request hash is refused and does not replace the receipt.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Receipt_key_reused_for_a_different_request_is_a_mismatch()
    {
        using var guard = new CancellationTokenSource(Guard);
        await CommitReceipt(Key(), HashA, [1], guard.Token);

        await using var tx = await Store.BeginTransactionAsync(guard.Token);
        var other = await Receipts(tx).ClaimReceiptAsync(Key(), HashB, Retention, guard.Token);
        var original = await Receipts(tx).ClaimReceiptAsync(Key(), HashA, Retention, guard.Token);

        Assert.Equal(ReceiptOutcome.RequestMismatch, other.Outcome);
        Assert.Equal(ReceiptOutcome.Replay, original.Outcome);
    }

    /// <summary>A transaction that rolls back leaves no receipt, so the work can run again.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Receipt_claimed_in_a_rolled_back_transaction_leaves_nothing()
    {
        using var guard = new CancellationTokenSource(Guard);
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            await Receipts(tx).ClaimReceiptAsync(Key(), HashA, Retention, guard.Token);
            await Receipts(tx).CompleteReceiptAsync(Key(), [1], guard.Token);
        }

        await using var again = await Store.BeginTransactionAsync(guard.Token);

        Assert.Equal(ReceiptOutcome.Claimed, (await Receipts(again).ClaimReceiptAsync(Key(), HashA, Retention, guard.Token)).Outcome);
    }

    /// <summary>A second claim of an open key waits for the first transaction, then replays its committed result.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Receipt_concurrent_duplicate_waits_for_the_first_transaction_and_replays_it()
    {
        using var guard = new CancellationTokenSource(Guard);
        await using var first = await Store.BeginTransactionAsync(guard.Token);
        await Receipts(first).ClaimReceiptAsync(Key(), HashA, Retention, guard.Token);
        await using var second = await Store.BeginTransactionAsync(guard.Token);

        var waiting = Task.Run(async () => await Receipts(second).ClaimReceiptAsync(Key(), HashA, Retention, guard.Token), guard.Token);

        // Blocking can only be shown over time. A store that releases the duplicate later than this still passes this assertion;
        // the outcome assertions below catch a wrong result.
        var finishedEarly = await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromMilliseconds(300), guard.Token)) == waiting;
        await Receipts(first).CompleteReceiptAsync(Key(), [4, 2], guard.Token);
        await first.CommitAsync(guard.Token);
        var claim = await waiting;

        Assert.False(finishedEarly);
        Assert.Equal(ReceiptOutcome.Replay, claim.Outcome);
        Assert.Equal(new byte[] { 4, 2 }, claim.Result!.Value.ToArray());
    }

    /// <summary>If the first transaction rolls back, the waiting duplicate gets the claim and runs the work.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Receipt_concurrent_duplicate_claims_when_the_first_transaction_rolls_back()
    {
        using var guard = new CancellationTokenSource(Guard);
        var first = await Store.BeginTransactionAsync(guard.Token);
        await Receipts(first).ClaimReceiptAsync(Key(), HashA, Retention, guard.Token);
        await using var second = await Store.BeginTransactionAsync(guard.Token);
        var waiting = Task.Run(async () => await Receipts(second).ClaimReceiptAsync(Key(), HashA, Retention, guard.Token), guard.Token);

        await first.DisposeAsync();

        Assert.Equal(ReceiptOutcome.Claimed, (await waiting).Outcome);
    }

    /// <summary>Ten concurrent callers with one key: exactly one claims, nine replay.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Receipt_concurrent_callers_with_one_key_run_the_work_once()
    {
        using var guard = new CancellationTokenSource(Guard);
        var runs = 0;

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(async () =>
        {
            await using var tx = await Store.BeginTransactionAsync(guard.Token);
            var claim = await Receipts(tx).ClaimReceiptAsync(Key(), HashA, Retention, guard.Token);
            if (claim.Outcome == ReceiptOutcome.Claimed)
            {
                Interlocked.Increment(ref runs);
                await Receipts(tx).CompleteReceiptAsync(Key(), [1], guard.Token);
            }

            await tx.CommitAsync(guard.Token);
            return claim.Outcome;
        }, guard.Token)));

        Assert.Equal(1, runs);
        Assert.Equal(9, outcomes.Count(o => o == ReceiptOutcome.Replay));
    }

    /// <summary>After its retention a receipt no longer replays: the key can be used again.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Receipt_expires_after_its_retention()
    {
        using var guard = new CancellationTokenSource(Guard);
        await CommitReceipt(Key(), HashA, [1], guard.Token);

        Time.Advance(Retention - TimeSpan.FromSeconds(1));
        await using (var before = await Store.BeginTransactionAsync(guard.Token))
        {
            Assert.Equal(ReceiptOutcome.Replay, (await Receipts(before).ClaimReceiptAsync(Key(), HashA, Retention, guard.Token)).Outcome);
        }

        Time.Advance(TimeSpan.FromSeconds(1));
        await using var after = await Store.BeginTransactionAsync(guard.Token);

        Assert.Equal(ReceiptOutcome.Claimed, (await Receipts(after).ClaimReceiptAsync(Key(), HashB, Retention, guard.Token)).Outcome);
    }

    /// <summary>Purge deletes only expired receipts and reports how many.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Receipt_purge_removes_expired_receipts_only()
    {
        using var guard = new CancellationTokenSource(Guard);
        await CommitReceipt(Key("old"), HashA, [1], guard.Token);
        Time.Advance(TimeSpan.FromHours(23));
        await CommitReceipt(Key("young"), HashA, [2], guard.Token);
        Time.Advance(TimeSpan.FromHours(2));

        int purged;
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            purged = await Receipts(tx).PurgeReceiptsAsync(100, guard.Token);
            await tx.CommitAsync(guard.Token);
        }

        await using var check = await Store.BeginTransactionAsync(guard.Token);
        Assert.Equal(1, purged);
        Assert.Equal(ReceiptOutcome.Replay, (await Receipts(check).ClaimReceiptAsync(Key("young"), HashA, Retention, guard.Token)).Outcome);
    }

    /// <summary>The tenant and the scope are part of the key.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Receipt_keys_are_scoped_by_tenant_and_scope()
    {
        using var guard = new CancellationTokenSource(Guard);
        await CommitReceipt(Key(), HashA, [1], guard.Token);

        await using var tx = await Store.BeginTransactionAsync(guard.Token);
        var otherTenant = await Receipts(tx).ClaimReceiptAsync(Key(tenant: "seller-2"), HashA, Retention, guard.Token);
        var otherScope = await Receipts(tx).ClaimReceiptAsync(Key(scope: "orders.cancel"), HashA, Retention, guard.Token);

        Assert.Equal(ReceiptOutcome.Claimed, otherTenant.Outcome);
        Assert.Equal(ReceiptOutcome.Claimed, otherScope.Outcome);
    }

    /// <summary>Completing a key this transaction did not claim is a programming error.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Receipt_cannot_be_completed_without_a_claim()
    {
        using var guard = new CancellationTokenSource(Guard);
        await using var tx = await Store.BeginTransactionAsync(guard.Token);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Receipts(tx).CompleteReceiptAsync(Key(), [1], guard.Token));
    }

    private async Task CommitReceipt(ReceiptKey key, byte[] hash, byte[] result, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        await Receipts(tx).ClaimReceiptAsync(key, hash, Retention, ct);
        await Receipts(tx).CompleteReceiptAsync(key, result, ct);
        await tx.CommitAsync(ct);
    }
}
