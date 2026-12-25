using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;

namespace Sinew.Store.CosmosDb.Tests;

/// <summary>What the store does when the service refuses, throttles or answers too late, and when another process is in the way.</summary>
[Trait("Category", "Integration")]
public sealed class CosmosFaultTests(CosmosEmulatorFixture emulator) : IDisposable
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));

    // A lost lock shows as a wait without end, so every case has a limit.
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(60));

    private CancellationToken Ct => _limit.Token;

    public void Dispose() => _limit.Dispose();

    public static TheoryData<string, int> LostAnswers() => new()
    {
        { nameof(FaultHandler.LoseResponse), 1 },
        { nameof(FaultHandler.LoseResponse), 2 },
        { nameof(FaultHandler.TimeOutAfterApplying), 1 },
        { nameof(FaultHandler.TimeOutAfterApplying), 3 },
        { nameof(FaultHandler.TimeOutBeforeApplying), 1 },
        { nameof(FaultHandler.TimeOutBeforeApplying), 3 },
    };

    [Theory]
    [MemberData(nameof(LostAnswers))]
    public async Task A_commit_without_an_answer_is_applied_exactly_once(string fault, int times)
    {
        var (test, store, handler, client) = await FaultyAsync();
        using var owned = client;
        var first = test.Message();
        var second = test.Message();
        var batches = handler.Fail(times, FaultHandler.IsBatch, Named(fault));

        await TestStore.CommitAsync(store, async tx =>
        {
            Assert.Equal(InboxOutcome.Recorded, await tx.RecordInboxAsync(Inbox("m-1"), Ct));
            await tx.StageAsync(first, Ct);
        }, Ct);
        await TestStore.CommitAsync(store, async tx => await tx.StageAsync(second, Ct), Ct);

        Assert.True(batches() > times);
        var claimed = await test.ClaimAllAsync(Ct);
        Assert.Equal([first.MessageId, second.MessageId], claimed.Select(row => row.Message.MessageId));
        Assert.Equal([1L, 2L], claimed.Select(row => row.Sequence));
        await TestStore.CommitAsync(test.Store, async tx => Assert.Equal(InboxOutcome.Duplicate, await tx.RecordInboxAsync(Inbox("m-1"), Ct)), Ct);
    }

    [Theory]
    [MemberData(nameof(LostAnswers))]
    public async Task An_enlisted_increment_is_applied_once_when_the_answer_is_lost(string fault, int times)
    {
        var (test, store, handler, client) = await FaultyAsync();
        using var owned = client;
        await test.Container.CreateItemAsync(new Stock { Id = "stock-1", Pk = test.Options.Partition, Count = 5 }, test.PartitionKey, cancellationToken: Ct);
        handler.Fail(times, FaultHandler.IsBatch, Named(fault));

        await TestStore.CommitAsync(store, tx =>
        {
            tx.Enlist(batch => batch.PatchItem("stock-1", [PatchOperation.Increment("/count", 1)]));
            return Task.CompletedTask;
        }, Ct);

        Assert.Equal(6, (await test.Container.ReadItemAsync<Stock>("stock-1", test.PartitionKey, cancellationToken: Ct)).Resource.Count);
    }

    [Fact]
    public async Task A_saga_update_without_an_answer_does_not_report_a_conflict_with_itself()
    {
        var (test, store, handler, client) = await FaultyAsync();
        using var owned = client;
        var saga = new SagaRecord { Key = new SagaKey(null, "checkout", "order-1"), Id = Guid.NewGuid(), Version = 0, State = new byte[] { 1 } };
        await TestStore.CommitAsync(store, async tx => await tx.InsertSagaAsync(saga, Ct), Ct);
        handler.Fail(1, FaultHandler.IsBatch, FaultHandler.LoseResponse);

        await TestStore.CommitAsync(store, async tx => await tx.UpdateSagaAsync(saga with { State = new byte[] { 2 } }, 0, Ct), Ct);

        await using var check = await test.Store.BeginTransactionAsync(Ct);
        var loaded = await check.LoadSagaAsync(saga.Key, Ct);
        Assert.Equal(1, loaded!.Version);
        Assert.Equal(new byte[] { 2 }, loaded.State);
    }

    [Fact]
    public async Task A_commit_that_never_gets_an_answer_says_that_the_outcome_is_unknown_and_can_be_repeated()
    {
        var (test, store, handler, client) = await FaultyAsync();
        using var owned = client;
        var message = test.Message();
        handler.Fail(int.MaxValue, FaultHandler.IsBatch, FaultHandler.TimeOutBeforeApplying);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => TestStore.CommitAsync(store, async tx => await tx.StageAsync(message, Ct), Ct));

        Assert.Contains("did not say", ex.Message, StringComparison.Ordinal);
        Assert.Empty(await test.ClaimAllAsync(Ct));
        handler.Script = null;
        await TestStore.CommitAsync(store, async tx => await tx.StageAsync(message, Ct), Ct);
        Assert.Single(await test.ClaimAllAsync(Ct));
    }

    [Fact]
    public async Task A_throttled_commit_waits_and_is_applied_once()
    {
        var (test, store, handler, client) = await FaultyAsync();
        using var owned = client;
        var batches = handler.Fail(3, FaultHandler.IsBatch, FaultHandler.Throttle);

        await TestStore.CommitAsync(store, async tx => await tx.StageAsync(test.Message(), Ct), Ct);

        Assert.Equal(4, batches());
        Assert.Single(await test.ClaimAllAsync(Ct));
    }

    [Fact]
    public async Task A_commit_that_stays_throttled_fails_with_429_writes_nothing_and_frees_its_locks()
    {
        var (test, store, handler, client) = await FaultyAsync();
        using var owned = client;
        handler.Fail(int.MaxValue, FaultHandler.IsBatch, FaultHandler.Throttle);

        var ex = await Assert.ThrowsAsync<CosmosException>(() => TestStore.CommitAsync(store, async tx =>
        {
            await tx.RecordInboxAsync(Inbox("m-1"), Ct);
            await tx.StageAsync(test.Message(), Ct);
        }, Ct));

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Contains("request units", ex.Message, StringComparison.Ordinal);
        Assert.Empty(await test.ClaimAllAsync(Ct));
        await using var next = await test.Store.BeginTransactionAsync(Ct);
        Assert.Equal(InboxOutcome.Recorded, await next.RecordInboxAsync(Inbox("m-1"), Ct));
    }

    [Theory]
    [InlineData(nameof(FaultHandler.LoseResponse))]
    [InlineData(nameof(FaultHandler.TimeOutAfterApplying))]
    public async Task A_claim_without_an_answer_still_returns_the_rows_it_took(string fault)
    {
        var (test, store, handler, client) = await FaultyAsync();
        using var owned = client;
        await StageAsync(test, 5);
        handler.Fail(1, FaultHandler.IsBatch, Named(fault));

        var claimed = await store.ClaimOutboxAsync(new OutboxClaim(0, "relay", 1, 10, TimeSpan.FromMinutes(5)), Ct);

        Assert.Equal([1L, 2, 3, 4, 5], claimed.Select(row => row.Sequence));
    }

    [Theory]
    [InlineData(nameof(FaultHandler.LoseResponse))]
    [InlineData(nameof(FaultHandler.TimeOutAfterApplying))]
    public async Task Marking_rows_sent_without_an_answer_counts_every_row(string fault)
    {
        var (test, store, handler, client) = await FaultyAsync();
        using var owned = client;
        await StageAsync(test, 5);
        var claimed = await store.ClaimOutboxAsync(new OutboxClaim(0, "relay", 1, 10, TimeSpan.FromMinutes(5)), Ct);
        handler.Fail(1, FaultHandler.IsBatch, Named(fault));

        Assert.Equal(5, await store.MarkSentAsync(claimed, 1, Ct));
        Assert.Empty(await test.ClaimAllAsync(Ct));
    }

    [Fact]
    public async Task A_lock_whose_answer_was_lost_does_not_block_the_transaction_that_took_it()
    {
        var (test, store, handler, client) = await FaultyAsync();
        using var owned = client;
        await using var tx = await store.BeginTransactionAsync(Ct);
        var creates = handler.Fail(1, FaultHandler.IsCreate, FaultHandler.LoseResponse);

        // The client may repeat the lost request itself, or give up; then the caller begins again.
        InboxOutcome outcome;
        try
        {
            outcome = await tx.RecordInboxAsync(Inbox("m-1"), Ct);
        }
        catch (Exception e) when (e is HttpRequestException or CosmosException)
        {
            await tx.DisposeAsync();
            await using var again = await store.BeginTransactionAsync(Ct);
            outcome = await again.RecordInboxAsync(Inbox("m-1"), Ct);
        }

        Assert.True(creates() >= 1);
        Assert.Equal(InboxOutcome.Recorded, outcome);
    }

    [Fact]
    public async Task A_lock_request_the_client_repeats_finds_its_own_lock()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        var id = DocumentId.Lock(DocumentId.Recurring("rebuild"));

        var first = await test.Store.Locks.TryAcquireAsync(id, "tx-1", Ct);

        Assert.NotNull(first);
        Assert.Equal(first, await test.Store.Locks.TryAcquireAsync(id, "tx-1", Ct));
        Assert.Null(await test.Store.Locks.TryAcquireAsync(id, "tx-2", Ct));
    }

    [Fact]
    public async Task A_commit_that_another_process_overtook_is_numbered_again_and_counted()
    {
        using var metrics = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var factory = metrics.GetRequiredService<IMeterFactory>();
        var conflicts = 0L;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, self) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, factory) && instrument.Name == "sinew.cosmosdb.sequence.conflicts")
                {
                    self.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref conflicts, value));
        listener.Start();
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        var first = new CosmosDbMessageStore(test.Container, _time, test.Options, new CosmosDbTelemetry(factory));
        await TestStore.CommitAsync(first, async tx => await tx.StageAsync(test.Message("a"), Ct), Ct);
        await StageAsync(test, 1);

        await TestStore.CommitAsync(first, async tx => await tx.StageAsync(test.Message("c"), Ct), Ct);

        Assert.Equal(1, Interlocked.Read(ref conflicts));
        var claimed = await test.ClaimAllAsync(Ct);
        Assert.Equal([1L, 2, 3], claimed.Select(row => row.Sequence));
        Assert.Equal(["a", "c"], [claimed[0].Message.MessageId, claimed[2].Message.MessageId]);
    }

    [Fact]
    public async Task A_rollback_that_cannot_release_its_lock_is_logged_without_naming_the_message()
    {
        var (test, _, handler, client) = await FaultyAsync();
        using var owned = client;
        var log = new RecordingLogger();
        var store = new CosmosDbMessageStore(client.GetContainer(test.Container.Database.Id, TestStore.ContainerId), _time, test.Options, new CosmosDbTelemetry(null, log));
        var tx = await store.BeginTransactionAsync(Ct);
        await tx.RecordInboxAsync(new InboxEntry("tenant-secret", "inventory", "message-secret", new byte[] { 1 }), Ct);
        handler.Fail(int.MaxValue, static request => request.Method == HttpMethod.Delete, FaultHandler.Throttle);

        await tx.DisposeAsync();

        var line = Assert.Single(log.Lines);
        Assert.Contains("1 locks", line, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Processes_that_commit_at_once_get_unique_sequences_in_commit_order_and_lose_nothing()
    {
        const int processes = 4;
        const int commits = 15;
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new List<long>();

        // A reader that takes rows while the processes write them: it must never see a sequence below one it saw before.
        var reader = Task.Run(async () =>
        {
            while (seen.Count < processes * commits)
            {
                seen.AddRange((await test.Store.ClaimOutboxAsync(new OutboxClaim(0, "relay", 1, 100, TimeSpan.FromHours(1)), stop.Token)).Select(row => row.Sequence));
            }
        }, stop.Token);
        await Task.WhenAll(Enumerable.Range(0, processes).Select(_ => Task.Run(async () =>
        {
            using var client = emulator.CreateClient();
            var store = test.InAnotherProcess(client);
            for (var i = 0; i < commits; i++)
            {
                await TestStore.CommitAsync(store, async tx => await tx.StageAsync(test.Message(), Ct), Ct);
            }
        }, Ct)));
        await reader.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        Assert.Equal(Enumerable.Range(1, processes * commits).Select(n => (long)n), seen);
    }

    [Fact]
    public async Task A_transaction_whose_expired_lock_was_taken_over_cannot_commit()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        using var client = emulator.CreateClient();
        var other = test.InAnotherProcess(client);
        await using var slow = await test.Store.BeginTransactionAsync(Ct);
        await slow.RecordInboxAsync(Inbox("m-1"), Ct);
        await slow.StageAsync(test.Message("from-slow"), Ct);

        _time.Advance(test.Options.LockDuration + TimeSpan.FromSeconds(1));
        await TestStore.CommitAsync(other, async tx =>
        {
            Assert.Equal(InboxOutcome.Recorded, await tx.RecordInboxAsync(Inbox("m-1"), Ct));
            await tx.StageAsync(test.Message("from-other"), Ct);
        }, Ct);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await slow.CommitAsync(Ct));

        Assert.Contains(nameof(CosmosDbStoreOptions.LockDuration), ex.Message, StringComparison.Ordinal);
        Assert.Equal("from-other", Assert.Single(await test.ClaimAllAsync(Ct)).Message.MessageId);
    }

    [Fact]
    public async Task A_transaction_longer_than_the_lock_duration_commits_when_nobody_took_over()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        await using var slow = await test.Store.BeginTransactionAsync(Ct);
        await slow.RecordInboxAsync(Inbox("m-1"), Ct);

        _time.Advance(test.Options.LockDuration * 3);
        await slow.CommitAsync(Ct);

        await TestStore.CommitAsync(test.Store, async tx => Assert.Equal(InboxOutcome.Duplicate, await tx.RecordInboxAsync(Inbox("m-1"), Ct)), Ct);
    }

    [Fact]
    public async Task A_message_cancelled_by_a_transaction_that_outlived_its_hold_is_sent_and_the_transaction_fails()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        var message = test.Message();
        await TestStore.CommitAsync(test.Store, async tx => await tx.StageAsync(message, Ct), Ct);
        await using var slow = await test.Store.BeginTransactionAsync(Ct);
        Assert.True(await slow.CancelStagedAsync(message.MessageId, null, Ct));

        _time.Advance(test.Options.LockDuration + TimeSpan.FromSeconds(1));
        Assert.Single(await test.ClaimAllAsync(Ct));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await slow.CommitAsync(Ct));
        Assert.Equal(1, (await test.Store.GetOutboxBacklogAsync(Ct)).Pending);
    }

    [Fact]
    public async Task A_process_with_an_old_fence_settles_nothing_after_another_process_adopted_the_rows()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        using var client = emulator.CreateClient();
        var other = test.InAnotherProcess(client);
        await StageAsync(test, 3);
        var stale = await test.Store.ClaimOutboxAsync(new OutboxClaim(0, "relay-a", 1, 10, TimeSpan.FromMinutes(5)), Ct);
        var adopted = await other.ClaimOutboxAsync(new OutboxClaim(0, "relay-b", 2, 1, TimeSpan.FromMinutes(5)), Ct);

        // One row is another's now. The two that are still held must not be lost with it.
        Assert.Equal(2, await test.Store.MarkSentAsync(stale, 1, Ct));
        Assert.Equal(1, await other.MarkSentAsync(adopted, 2, Ct));
        Assert.Equal(0, await other.ReleaseOutboxAsync(adopted, 2, "late", Ct));
    }

    [Fact]
    public async Task Rows_named_by_message_id_are_settled_only_under_the_fence_that_claimed_them()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        await TestStore.CommitAsync(test.Store, async tx =>
        {
            await tx.StageAsync(test.Message("sent"), Ct);
            await tx.StageAsync(test.Message("failed"), Ct);
        }, Ct);
        await test.ClaimAllAsync(Ct, fence: 5);

        Assert.Equal(0, await test.Store.MarkSentAsync(["sent"], 4, Ct));
        Assert.Equal(0, await test.Store.MarkSentAsync(Array.Empty<string>(), 5, Ct));
        Assert.Equal(1, await test.Store.MarkSentAsync(["sent"], 5, Ct));
        Assert.Equal(1, await test.Store.ReleaseOutboxAsync(["failed", "unknown"], 5, "broker down", Ct));

        var again = Assert.Single(await test.ClaimAllAsync(Ct, fence: 6));
        Assert.Equal(("failed", 1), (again.Message.MessageId, again.Attempts));
    }

    [Fact]
    public async Task A_transaction_takes_99_messages_and_refuses_100_without_writing_any()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => StageAsync(test, 100));

        Assert.Contains("101 operations", ex.Message, StringComparison.Ordinal);
        Assert.Empty(await test.ClaimAllAsync(Ct));
        await StageAsync(test, 99);
        Assert.Equal(99, (await test.ClaimAllAsync(Ct)).Count);
    }

    [Fact]
    public async Task A_transaction_larger_than_2_MB_is_refused_with_the_reason()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TestStore.CommitAsync(test.Store, async tx => await tx.StageAsync(test.Message(payloadBytes: 1_600_000), Ct), Ct));

        Assert.Contains("2 MB", ex.Message, StringComparison.Ordinal);
        Assert.Empty(await test.ClaimAllAsync(Ct));
    }

    [Fact]
    public async Task An_unreachable_account_fails_when_a_transaction_begins_so_a_health_check_sees_it()
    {
        var (_, store, handler, client) = await FaultyAsync();
        using var owned = client;
        handler.Fail(int.MaxValue, static _ => true, FaultHandler.TimeOutBeforeApplying);

        await Assert.ThrowsAnyAsync<Exception>(async () => await store.BeginTransactionAsync(Ct));
    }

    private sealed class RecordingLogger : ILogger<CosmosDbMessageStore>
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue($"{eventId.Id} {formatter(state, exception)} {exception}");
    }

    private static Fault Named(string fault) => fault switch
    {
        nameof(FaultHandler.LoseResponse) => FaultHandler.LoseResponse,
        nameof(FaultHandler.TimeOutAfterApplying) => FaultHandler.TimeOutAfterApplying,
        nameof(FaultHandler.TimeOutBeforeApplying) => FaultHandler.TimeOutBeforeApplying,
        _ => throw new ArgumentOutOfRangeException(nameof(fault)),
    };

    private static InboxEntry Inbox(string messageId) => new(null, "inventory", messageId, new byte[] { 1 });

    private Task StageAsync(TestStore test, int count) => TestStore.CommitAsync(test.Store, async tx =>
    {
        for (var i = 0; i < count; i++)
        {
            await tx.StageAsync(test.Message(), Ct);
        }
    }, Ct);

    private async Task<(TestStore Test, CosmosDbMessageStore Store, FaultHandler Handler, CosmosClient Client)> FaultyAsync()
    {
        var test = await TestStore.CreateAsync(emulator, _time, Ct);
        var handler = new FaultHandler();
        var client = emulator.CreateClient(handler);
        return (test, test.InAnotherProcess(client), handler, client);
    }
}
