using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>The hosted maintenance loop removes what the store keeps only for a while: completed saga tombstones past their purge time.</summary>
public class MaintenanceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly SagaKey Key = new("acme", "checkout", "order-1");

    private static async Task InsertCompletedSagaAsync(SharedInfrastructure shared, DateTimeOffset purgeAfter)
    {
        await using var transaction = await shared.Store.BeginTransactionAsync(Ct);
        await transaction.InsertSagaAsync(
            new SagaRecord
            {
                Key = Key,
                Id = Guid.NewGuid(),
                Version = 0,
                Status = SagaStatus.Completed,
                State = Array.Empty<byte>(),
                CompletedAt = shared.Time.GetUtcNow(),
                PurgeAfter = purgeAfter,
            },
            Ct);
        await transaction.CommitAsync(Ct);
    }

    private static async Task<bool> ExistsAsync(SharedInfrastructure shared)
    {
        await using var transaction = await shared.Store.BeginTransactionAsync(Ct);
        return await transaction.LoadSagaAsync(Key, Ct) is not null;
    }

    [Fact]
    public async Task Tombstone_is_purged_once_its_retention_has_passed_and_not_before()
    {
        await using var shared = new SharedInfrastructure();
        await InsertCompletedSagaAsync(shared, shared.Time.GetUtcNow() + TimeSpan.FromMinutes(10));
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.MaintenanceInterval = TimeSpan.FromMinutes(1)));
        await app.StartAsync(Ct);

        // Several maintenance runs happen before the purge time: the tombstone must survive them.
        await shared.WithClockAsync(() => shared.Time.GetUtcNow() > new DateTimeOffset(2026, 12, 6, 9, 5, 0, TimeSpan.Zero), TimeSpan.FromSeconds(20));
        var survivedBeforeRetention = await ExistsAsync(shared);
        await shared.WithClockAsync(() => shared.Time.GetUtcNow() > new DateTimeOffset(2026, 12, 6, 9, 12, 0, TimeSpan.Zero), TimeSpan.FromSeconds(20));
        await app.StopAsync(Ct);

        Assert.True(survivedBeforeRetention);
        Assert.False(await ExistsAsync(shared));
    }

    [Fact]
    public async Task Host_with_maintenance_switched_off_leaves_the_tombstone()
    {
        await using var shared = new SharedInfrastructure();
        await InsertCompletedSagaAsync(shared, shared.Time.GetUtcNow() - TimeSpan.FromMinutes(1));
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host =>
        {
            host.RunMaintenance = false;
            host.MaintenanceInterval = TimeSpan.FromMinutes(1);
        }));
        await app.StartAsync(Ct);

        await shared.WithClockAsync(() => shared.Time.GetUtcNow() > new DateTimeOffset(2026, 12, 6, 9, 10, 0, TimeSpan.Zero), TimeSpan.FromSeconds(20));
        await app.StopAsync(Ct);

        Assert.True(await ExistsAsync(shared));
    }

    [Fact]
    public async Task Maintenance_survives_a_store_failure_and_purges_on_a_later_run()
    {
        await using var shared = new SharedInfrastructure();
        await InsertCompletedSagaAsync(shared, shared.Time.GetUtcNow() - TimeSpan.FromMinutes(1));
        var flaky = new FlakyPurgeStore(shared.Store);
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.MaintenanceInterval = TimeSpan.FromMinutes(1)), store: flaky);
        await app.StartAsync(Ct);

        await shared.WithClockAsync(() => flaky.Calls >= 2 && flaky.Purges >= 1);
        await app.StopAsync(Ct);

        Assert.False(await ExistsAsync(shared));
    }

    /// <summary>Fails the first purge, as a database that is briefly down would.</summary>
    private sealed class FlakyPurgeStore(IMessageStore inner) : IMessageStore
    {
        private int _calls;
        private int _purges;

        public int Calls => Volatile.Read(ref _calls);

        public int Purges => Volatile.Read(ref _purges);

        public ILeaseStore Leases => inner.Leases;

        public ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct) => inner.BeginTransactionAsync(ct);

        public ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct) => inner.ClaimOutboxAsync(claim, ct);

        public ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct) => inner.MarkSentAsync(messageIds, fence, ct);

        public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct) =>
            inner.ReleaseOutboxAsync(messageIds, fence, failure, ct);

        public async ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                throw new InvalidOperationException("database unavailable");
            }

            var purged = await inner.PurgeSagasAsync(maxRecords, ct);
            Interlocked.Increment(ref _purges);
            return purged;
        }
    }
}
