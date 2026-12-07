using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>
/// The retention loop: what a cycle deletes, how much, what it never deletes, and that it survives a failing kind. The store-level rules
/// (strictly older, sent rows only, open transactions) are the conformance kit's; these cases are about the loop and its options.
/// </summary>
public class RetentionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    private static RetentionRunner Runner(IRetentionStore store, RetentionOptions options, TestMeterFactory? meters = null) =>
        new(store, options, new MessagingTelemetry(meters));

    [Fact]
    public async Task A_cycle_deletes_only_the_kinds_that_are_set()
    {
        var store = new RecordingRetentionStore();
        var options = new RetentionOptions { SentOutbox = Day, ExpiredReceipts = false };

        await Runner(store, options).RunCycleAsync(Ct);

        Assert.Equal(["outbox"], store.Calls);
    }

    [Fact]
    public async Task By_default_only_expired_receipts_are_deleted()
    {
        var store = new RecordingRetentionStore();

        await Runner(store, new RetentionOptions()).RunCycleAsync(Ct);

        Assert.Equal(["receipt"], store.Calls);
    }

    [Fact]
    public async Task Each_kind_gets_its_own_age()
    {
        var store = new RecordingRetentionStore();
        var options = new RetentionOptions
        {
            SentOutbox = TimeSpan.FromDays(2),
            Inbox = TimeSpan.FromDays(7),
            ResolvedQuarantine = TimeSpan.FromDays(90),
            ExpiredReceipts = false,
        };

        await Runner(store, options).RunCycleAsync(Ct);

        Assert.Equal(TimeSpan.FromDays(2), store.Ages["outbox"]);
        Assert.Equal(TimeSpan.FromDays(7), store.Ages["inbox"]);
        Assert.Equal(TimeSpan.FromDays(90), store.Ages["quarantine"]);
    }

    [Fact]
    public async Task A_cycle_stops_after_the_batch_limit_even_when_every_batch_is_full()
    {
        var store = new RecordingRetentionStore { Backlog = 10_000 };
        var options = new RetentionOptions { SentOutbox = Day, BatchSize = 100, MaxBatchesPerCycle = 3, ExpiredReceipts = false };

        var cycle = await Runner(store, options).RunCycleAsync(Ct);

        Assert.Equal(300, cycle.Outbox);
        Assert.Equal(3, store.Calls.Count);
        Assert.All(store.BatchSizes, size => Assert.Equal(100, size));
    }

    [Fact]
    public async Task A_cycle_stops_at_the_first_short_batch()
    {
        var store = new RecordingRetentionStore { Backlog = 250 };
        var options = new RetentionOptions { SentOutbox = Day, BatchSize = 100, MaxBatchesPerCycle = 20, ExpiredReceipts = false };

        var cycle = await Runner(store, options).RunCycleAsync(Ct);

        Assert.Equal(250, cycle.Outbox);
        Assert.Equal(3, store.Calls.Count);
    }

    [Fact]
    public async Task A_kind_that_fails_is_counted_and_does_not_stop_the_other_kinds()
    {
        var store = new RecordingRetentionStore { FailKind = "inbox", Backlog = 5 };
        var options = new RetentionOptions { SentOutbox = Day, Inbox = Day, ResolvedQuarantine = Day, ExpiredReceipts = true };
        using var meters = new TestMeterFactory();
        using var measure = new Measurements(meters);

        var cycle = await Runner(store, options, meters).RunCycleAsync(Ct);

        Assert.Equal(5, cycle.Outbox);
        Assert.Equal(0, cycle.Inbox);
        Assert.Equal(5, cycle.Quarantine);
        Assert.Equal(5, cycle.Receipts);
        Assert.Equal(1, measure.Sum("sinew.retention.failures", "sinew.kind", "inbox"));
        Assert.Equal(0, measure.Sum("sinew.retention.failures", "sinew.kind", "outbox"));
    }

    [Fact]
    public async Task Rows_deleted_are_counted_per_kind()
    {
        var store = new RecordingRetentionStore { Backlog = 7 };
        var options = new RetentionOptions { SentOutbox = Day, ResolvedQuarantine = Day, ExpiredReceipts = false };
        using var meters = new TestMeterFactory();
        using var measure = new Measurements(meters);

        await Runner(store, options, meters).RunCycleAsync(Ct);

        Assert.Equal(7, measure.Sum("sinew.retention.deleted", "sinew.kind", "outbox"));
        Assert.Equal(7, measure.Sum("sinew.retention.deleted", "sinew.kind", "quarantine"));
        Assert.Equal(0, measure.Sum("sinew.retention.deleted", "sinew.kind", "inbox"));
    }

    [Fact]
    public async Task A_cancelled_cycle_is_not_counted_as_a_failure()
    {
        var store = new RecordingRetentionStore { Backlog = 5 };
        using var meters = new TestMeterFactory();
        using var measure = new Measurements(meters);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await Runner(store, new RetentionOptions { SentOutbox = Day }, meters).RunCycleAsync(cancelled.Token));

        Assert.Equal(0, measure.Sum("sinew.retention.failures"));
    }

    [Fact]
    public void An_inbox_window_below_the_minimum_is_refused_with_the_reason()
    {
        var options = new RetentionOptions { Inbox = TimeSpan.FromMinutes(5) };

        var failure = Assert.Throws<ArgumentOutOfRangeException>(options.Validate);

        Assert.Contains("redeliver", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Nonsense_settings_are_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(new RetentionOptions { SentOutbox = TimeSpan.Zero }.Validate);
        Assert.Throws<ArgumentOutOfRangeException>(new RetentionOptions { ResolvedQuarantine = TimeSpan.FromDays(-1) }.Validate);
        Assert.Throws<ArgumentOutOfRangeException>(new RetentionOptions { Interval = TimeSpan.Zero }.Validate);
        Assert.Throws<ArgumentOutOfRangeException>(new RetentionOptions { BatchSize = 0 }.Validate);
        Assert.Throws<ArgumentOutOfRangeException>(new RetentionOptions { MaxBatchesPerCycle = 0 }.Validate);
    }

    [Fact]
    public void The_defaults_delete_nothing_that_matters()
    {
        var options = new RetentionOptions();

        Assert.Null(options.SentOutbox);
        Assert.Null(options.Inbox);
        Assert.Null(options.ResolvedQuarantine);
        options.Validate();
    }

    // The point of the inbox window: a redelivery inside it is a duplicate however many cycles ran, and only after it may the handler
    // run again. The store kit proves the boundary per store; this proves the loop passes the configured window through unchanged.
    [Fact]
    public async Task The_loop_never_deletes_an_inbox_record_inside_the_window()
    {
        await using var shared = new SharedInfrastructure();
        var entry = new InboxEntry(null, "inventory", "m-1", new byte[] { 1, 2, 3 });
        Assert.Equal(InboxOutcome.Recorded, await RecordAsync(shared.Store, entry));
        var runner = Runner(shared.Store, new RetentionOptions { Inbox = TimeSpan.FromDays(7), ExpiredReceipts = false });

        shared.Time.Advance(TimeSpan.FromDays(6));
        await runner.RunCycleAsync(Ct);
        Assert.Equal(InboxOutcome.Duplicate, await RecordAsync(shared.Store, entry));

        shared.Time.Advance(TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1));
        var cycle = await runner.RunCycleAsync(Ct);
        Assert.Equal(1, cycle.Inbox);
        Assert.Equal(InboxOutcome.Recorded, await RecordAsync(shared.Store, entry));
    }

    [Fact]
    public async Task The_hosted_loop_runs_a_cycle_at_start_and_then_every_interval()
    {
        await using var shared = new SharedInfrastructure();
        var entry = new InboxEntry(null, "inventory", "m-1", new byte[] { 1, 2, 3 });
        await RecordAsync(shared.Store, entry);
        await using var app = HostedApp.Create(shared, messaging =>
        {
            messaging.UseHost();
            messaging.UseRetention(retention =>
            {
                retention.Inbox = TimeSpan.FromHours(2);
                retention.Interval = TimeSpan.FromMinutes(5);
            });
        });
        await app.StartAsync(Ct);

        // The record is young at the first cycle and old enough at a later one; only the interval loop can delete it.
        await shared.WithClockAsync(() => shared.Measure.Sum("sinew.retention.deleted", "sinew.kind", "inbox") > 0 || shared.Time.GetUtcNow() > new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero), TimeSpan.FromMinutes(1));
        await app.StopAsync(Ct);

        Assert.Equal(1, shared.Measure.Sum("sinew.retention.deleted", "sinew.kind", "inbox"));
    }

    [Fact]
    public async Task A_host_without_retention_deletes_nothing()
    {
        await using var shared = new SharedInfrastructure();
        var entry = new InboxEntry(null, "inventory", "m-1", new byte[] { 1, 2, 3 });
        await RecordAsync(shared.Store, entry);
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost());
        await app.StartAsync(Ct);

        shared.Time.Advance(TimeSpan.FromDays(400));
        await shared.WithClockAsync(() => shared.Time.GetUtcNow() > new DateTimeOffset(2027, 12, 6, 12, 0, 0, TimeSpan.Zero), TimeSpan.FromHours(6));
        await app.StopAsync(Ct);

        Assert.Equal(InboxOutcome.Duplicate, await RecordAsync(shared.Store, entry));
    }

    [Fact]
    public async Task A_store_without_retention_support_stops_the_host_from_starting()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(
            shared,
            messaging =>
            {
                messaging.UseHost();
                messaging.UseRetention();
            },
            store: new NoRetentionStore(shared.Store));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await app.StartAsync(Ct));

        Assert.Contains("IRetentionStore", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Retention_without_a_host_is_refused_at_registration()
    {
        var services = new ServiceCollection();

        var failure = Assert.Throws<InvalidOperationException>(() => services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.UseRetention();
        }));

        Assert.Contains("UseHost", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Retention_runs_only_where_maintenance_runs()
    {
        await using var shared = new SharedInfrastructure();
        var entry = new InboxEntry(null, "inventory", "m-1", new byte[] { 1, 2, 3 });
        await RecordAsync(shared.Store, entry);
        await using var app = HostedApp.Create(shared, messaging =>
        {
            messaging.UseHost(host => host.RunMaintenance = false);
            messaging.UseRetention(retention => retention.Inbox = TimeSpan.FromHours(2));
        });
        await app.StartAsync(Ct);

        await shared.WithClockAsync(() => shared.Time.GetUtcNow() > new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero), TimeSpan.FromMinutes(5));
        await app.StopAsync(Ct);

        Assert.Equal(InboxOutcome.Duplicate, await RecordAsync(shared.Store, entry));
    }

    private static async Task<InboxOutcome> RecordAsync(InMemoryMessageStore store, InboxEntry entry)
    {
        await using var transaction = await store.BeginTransactionAsync(Ct);
        var outcome = await transaction.RecordInboxAsync(entry, Ct);
        await transaction.CommitAsync(Ct);
        return outcome;
    }

    /// <summary>A retention store that records what it was asked and pretends to hold <see cref="Backlog"/> rows of every kind.</summary>
    private sealed class RecordingRetentionStore : IRetentionStore
    {
        public int Backlog { get; set; }

        public string? FailKind { get; set; }

        public List<string> Calls { get; } = [];

        public List<int> BatchSizes { get; } = [];

        public Dictionary<string, TimeSpan> Ages { get; } = [];

        // One backlog per kind, so a second kind is not starved by the first having used it up.
        private readonly Dictionary<string, int> _left = [];

        public ValueTask<int> DeleteSentOutboxAsync(TimeSpan minAge, int maxRows, CancellationToken ct) => Delete("outbox", minAge, maxRows, ct);

        public ValueTask<int> DeleteInboxAsync(TimeSpan minAge, int maxRows, CancellationToken ct) => Delete("inbox", minAge, maxRows, ct);

        public ValueTask<int> DeleteResolvedQuarantineAsync(TimeSpan minAge, int maxRows, CancellationToken ct) => Delete("quarantine", minAge, maxRows, ct);

        public ValueTask<int> DeleteExpiredReceiptsAsync(int maxRows, CancellationToken ct) => Delete("receipt", null, maxRows, ct);

        private ValueTask<int> Delete(string kind, TimeSpan? age, int maxRows, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls.Add(kind);
            BatchSizes.Add(maxRows);
            if (age is { } value)
            {
                Ages[kind] = value;
            }

            if (kind == FailKind)
            {
                throw new InvalidOperationException("deadlock");
            }

            var left = _left.GetValueOrDefault(kind, Backlog);
            var deleted = Math.Min(left, maxRows);
            _left[kind] = left - deleted;
            return new ValueTask<int>(deleted);
        }
    }

    /// <summary>Hides the in-memory store's retention interfaces, as a third-party store written before they existed would.</summary>
    private sealed class NoRetentionStore(IMessageStore inner) : IMessageStore
    {
        public ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct) => inner.BeginTransactionAsync(ct);

        public ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct) => inner.ClaimOutboxAsync(claim, ct);

        public ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct) => inner.MarkSentAsync(messageIds, fence, ct);

        public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct) =>
            inner.ReleaseOutboxAsync(messageIds, fence, failure, ct);

        public ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct) => inner.PurgeSagasAsync(maxRecords, ct);

        public ILeaseStore Leases => inner.Leases;
    }
}
