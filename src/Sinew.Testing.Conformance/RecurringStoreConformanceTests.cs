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
/// Conformance cases for recurring schedule state (<see cref="IRecurringTransaction"/>). Derive a test class and implement
/// <see cref="CreateStoreAsync"/>. Opt-in and separate from <see cref="StoreConformanceTests"/>.
/// </summary>
public abstract class RecurringStoreConformanceTests : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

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

    private static IRecurringTransaction Recurring(IStoreTransaction tx) =>
        tx as IRecurringTransaction ?? throw new InvalidOperationException($"{tx.GetType().Name} does not implement IRecurringTransaction.");

    private DateTimeOffset At(int minutes) => Time.GetUtcNow().AddMinutes(minutes);

    private async Task<RecurringRecord> SyncAsync(string name, string schedule, DateTimeOffset firstDue, CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        var row = await Recurring(tx).SyncRecurringAsync(name, schedule, firstDue, ct);
        await tx.CommitAsync(ct);
        return row;
    }

    private async Task<IReadOnlyList<RecurringRecord>> DueAsync(CancellationToken ct)
    {
        await using var tx = await Store.BeginTransactionAsync(ct);
        return await Recurring(tx).ListDueRecurringAsync(100, ct);
    }

    /// <summary>
    /// Listing due schedules by name applies the names before the limit, so due rows of schedules a service no longer defines cannot fill
    /// the page.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Recurring_list_due_by_name_applies_the_names_before_the_limit()
    {
        using var guard = new CancellationTokenSource(Guard);
        await SyncAsync("archive", "every 900s", At(1), guard.Token);
        await SyncAsync("rebuild", "every 900s", At(2), guard.Token);
        await SyncAsync("report", "every 900s", At(30), guard.Token);
        Time.Advance(TimeSpan.FromMinutes(3));

        await using var tx = await Store.BeginTransactionAsync(guard.Token);
        var due = await Recurring(tx).ListDueRecurringAsync(["rebuild", "report"], 1, guard.Token);

        Assert.Equal("rebuild", Assert.Single(due).Name);
    }

    /// <summary>A new schedule is created with the first due time and version zero.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Recurring_sync_creates_a_schedule()
    {
        using var guard = new CancellationTokenSource(Guard);

        var row = await SyncAsync("rebuild", "every 900s", At(15), guard.Token);

        Assert.Equal(new RecurringRecord("rebuild", "every 900s", At(15), null, 0), row);
    }

    /// <summary>Syncing an unchanged schedule keeps its state, so a restart neither moves nor repeats an occurrence.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Recurring_sync_of_an_unchanged_schedule_keeps_its_state()
    {
        using var guard = new CancellationTokenSource(Guard);
        await SyncAsync("rebuild", "every 900s", At(15), guard.Token);

        var again = await SyncAsync("rebuild", "every 900s", At(999), guard.Token);

        Assert.Equal(At(15), again.NextDue);
        Assert.Equal(0, again.Version);
    }

    /// <summary>A changed schedule text recomputes the next due time and bumps the version.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Recurring_sync_of_a_changed_schedule_replaces_the_next_due_time()
    {
        using var guard = new CancellationTokenSource(Guard);
        await SyncAsync("rebuild", "every 900s", At(15), guard.Token);

        var changed = await SyncAsync("rebuild", "every 600s", At(10), guard.Token);

        Assert.Equal("every 600s", changed.Schedule);
        Assert.Equal(At(10), changed.NextDue);
        Assert.Equal(1, changed.Version);
    }

    /// <summary>Only schedules due on the store's clock are listed, earliest first.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Recurring_list_returns_due_schedules_earliest_first()
    {
        using var guard = new CancellationTokenSource(Guard);
        await SyncAsync("b", "every 60s", At(20), guard.Token);
        await SyncAsync("a", "every 60s", At(10), guard.Token);
        await SyncAsync("later", "every 60s", At(60), guard.Token);

        Assert.Empty(await DueAsync(guard.Token));
        Time.Advance(TimeSpan.FromMinutes(25));
        var due = await DueAsync(guard.Token);

        Assert.Equal(["a", "b"], due.Select(r => r.Name).ToArray());
    }

    /// <summary>Advance moves the schedule, records the fired time and bumps the version.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Recurring_advance_with_the_current_version_succeeds()
    {
        using var guard = new CancellationTokenSource(Guard);
        await SyncAsync("rebuild", "every 900s", At(0), guard.Token);

        bool advanced;
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            advanced = await Recurring(tx).AdvanceRecurringAsync("rebuild", 0, At(15), At(0), guard.Token);
            await tx.CommitAsync(guard.Token);
        }

        var row = await SyncAsync("rebuild", "every 900s", At(999), guard.Token);
        Assert.True(advanced);
        Assert.Equal(new RecurringRecord("rebuild", "every 900s", At(15), At(0), 1), row);
    }

    /// <summary>A stale version, or an unknown schedule, is refused.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Recurring_advance_with_a_stale_version_or_unknown_name_is_refused()
    {
        using var guard = new CancellationTokenSource(Guard);
        await SyncAsync("rebuild", "every 900s", At(0), guard.Token);
        await using var tx = await Store.BeginTransactionAsync(guard.Token);

        Assert.False(await Recurring(tx).AdvanceRecurringAsync("rebuild", 5, At(15), At(0), guard.Token));
        Assert.False(await Recurring(tx).AdvanceRecurringAsync("unknown", 0, At(15), At(0), guard.Token));
    }

    /// <summary>A rolled-back advance leaves the schedule as it was, so the occurrence is still due.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Recurring_advance_in_a_rolled_back_transaction_changes_nothing()
    {
        using var guard = new CancellationTokenSource(Guard);
        await SyncAsync("rebuild", "every 900s", At(0), guard.Token);
        await using (var tx = await Store.BeginTransactionAsync(guard.Token))
        {
            Assert.True(await Recurring(tx).AdvanceRecurringAsync("rebuild", 0, At(15), At(0), guard.Token));
        }

        var due = await DueAsync(guard.Token);

        Assert.Equal(0, Assert.Single(due).Version);
    }

    /// <summary>Of many transactions that advance one version at once, exactly one succeeds and commits.</summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task Recurring_concurrent_advances_of_one_version_let_exactly_one_win()
    {
        using var guard = new CancellationTokenSource(Guard);
        await SyncAsync("rebuild", "every 900s", At(0), guard.Token);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await using var tx = await Store.BeginTransactionAsync(guard.Token);
            var won = await Recurring(tx).AdvanceRecurringAsync("rebuild", 0, At(15), At(0), guard.Token);
            if (won)
            {
                await tx.CommitAsync(guard.Token);
            }

            return won;
        }, guard.Token)));

        Assert.Equal(1, results.Count(r => r));
    }
}
