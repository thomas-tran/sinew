using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Time.Testing;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>The host compares its clock with the database's and reports a difference that could break a lease.</summary>
public class ClockSkewProbeTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(500);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0, HealthStatus.Healthy)]
    [InlineData(0.8, HealthStatus.Healthy)]
    [InlineData(1.5, HealthStatus.Degraded)]
    [InlineData(-1.5, HealthStatus.Degraded)]
    public async Task The_relay_check_is_degraded_when_the_host_clock_is_too_far_from_the_database(double skewSeconds, HealthStatus expected)
    {
        // The lease of HostedApp is 10 seconds, so the default limit is a twelfth of it: 0.83 seconds.
        await using var shared = new SharedInfrastructure();
        var store = new ClockedStore(shared.Store, shared.Time) { HostAhead = TimeSpan.FromSeconds(skewSeconds) };
        await using var app = HostedApp.Create(shared, store: store);
        await app.StartAsync(Ct);

        await WaitAsync(() => shared.Measure.ObserveAnyDouble("sinew.clock.skew") is not null && app.Relay.GetStatus().LastCycleCompletedAt is not null);
        var result = await new OutboxRelayHealthCheck(app.Relay).CheckHealthAsync(new HealthCheckContext(), Ct);
        var gauge = shared.Measure.ObserveAnyDouble("sinew.clock.skew");
        await app.StopAsync(Ct);

        Assert.Equal(expected, result.Status);
        Assert.Equal(skewSeconds, gauge!.Value, 3);
        Assert.True(result.Data.ContainsKey("clock_skew_seconds"));
    }

    [Fact]
    public async Task A_slow_answer_is_not_mistaken_for_a_wrong_clock()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));
        await using var app = Outbox(time, out var store);
        store.RoundTrip = TimeSpan.FromSeconds(20);

        var sample = await ProbeOnceAsync(store, time, app);

        // The answer was read at the start of the round trip here, the worst case: the estimate is off by half of it, and says so.
        Assert.Equal(TimeSpan.FromSeconds(10), sample.Error);
        Assert.False(sample.IsOverLimit);
    }

    [Fact]
    public async Task The_fastest_of_several_answers_is_used()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));
        await using var app = Outbox(time, out var store);
        store.HostAhead = TimeSpan.FromSeconds(5);
        store.RoundTrips = new Queue<TimeSpan>([TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)]);

        var sample = await ProbeOnceAsync(store, time, app);

        Assert.Equal(TimeSpan.FromSeconds(0.5), sample.Error);
        Assert.True(sample.IsOverLimit);
    }

    [Fact]
    public async Task A_failed_probe_keeps_the_last_value()
    {
        await using var shared = new SharedInfrastructure();
        var store = new ClockedStore(shared.Store, shared.Time) { HostAhead = TimeSpan.FromSeconds(7) };
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.ClockProbeInterval = TimeSpan.FromSeconds(10)), store: store);
        await app.StartAsync(Ct);
        await WaitAsync(() => shared.Measure.ObserveAnyDouble("sinew.clock.skew") is not null);

        store.Fail = true;
        var before = store.Calls;
        await shared.WithClockAsync(() => store.Calls >= before + 2, Step);
        var gauge = shared.Measure.ObserveAnyDouble("sinew.clock.skew");
        await app.StopAsync(Ct);

        Assert.Equal(7, gauge!.Value, 3);
    }

    [Fact]
    public async Task A_store_without_a_clock_of_its_own_reports_nothing()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared);
        await app.StartAsync(Ct);
        await shared.WithClockAsync(() => app.Relay.GetStatus().LastCycleCompletedAt is not null, Step);
        await app.StopAsync(Ct);

        Assert.Null(shared.Measure.ObserveAnyDouble("sinew.clock.skew"));
    }

    [Fact]
    public async Task A_zero_interval_turns_the_probe_off()
    {
        await using var shared = new SharedInfrastructure();
        var store = new ClockedStore(shared.Store, shared.Time);
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.ClockProbeInterval = TimeSpan.Zero), store: store);
        await app.StartAsync(Ct);
        await shared.WithClockAsync(() => app.Relay.GetStatus().LastCycleCompletedAt is not null, Step);
        await app.StopAsync(Ct);

        Assert.Equal(0, store.Calls);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(1, 0)]
    public void Settings_that_cannot_work_are_refused(int intervalSeconds, int maxSkewSeconds) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.UseHost(host =>
            {
                host.ClockProbeInterval = TimeSpan.FromSeconds(intervalSeconds);
                host.MaxClockSkew = TimeSpan.FromSeconds(maxSkewSeconds);
            });
        }));

    // The first probe and the first relay cycle run at once. The fake clock stands still meanwhile, so the measurement is exact.
    private static async Task WaitAsync(Func<bool> condition)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(5, guard.Token);
        }
    }

    private static OutboxRelay Relay(IMessageStore store, TimeProvider time, InMemoryTransport broker) =>
        new(store, broker, time, new RelayOptions());

    private static Broker Outbox(FakeTimeProvider time, out ClockedStore store)
    {
        store = new ClockedStore(new InMemoryMessageStore(time), time);
        return new Broker(new InMemoryTransport("memory", time));
    }

    private static async Task<ClockSkewSample> ProbeOnceAsync(ClockedStore store, FakeTimeProvider time, Broker broker)
    {
        using var relay = Relay(store, time, broker.Transport);
        using var probe = new ClockSkewProbe(store, new MessagingHostOptions(), new RelayOptions(), new MessagingTelemetry(null), time, relay);
        await probe.StartAsync(Ct);
        await WaitAsync(() => relay.GetStatus().ClockSkew is not null);
        await probe.StopAsync(Ct);
        return relay.GetStatus().ClockSkew!;
    }

    private sealed record Broker(InMemoryTransport Transport) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Transport.DisposeAsync();
    }

    /// <summary>The in-memory store with a database clock that differs from the host clock and may answer slowly.</summary>
    private sealed class ClockedStore(InMemoryMessageStore inner, FakeTimeProvider time) : IMessageStore, IStoreClock
    {
        private int _calls;

        public TimeSpan HostAhead { get; set; }

        public TimeSpan RoundTrip { get; set; }

        public Queue<TimeSpan> RoundTrips { get; set; } = [];

        public bool Fail { get; set; }

        public int Calls => Volatile.Read(ref _calls);

        public ILeaseStore Leases => inner.Leases;

        public ValueTask<DateTimeOffset> GetStoreTimeAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            if (Fail)
            {
                throw new InvalidOperationException("The database is down.");
            }

            var now = time.GetUtcNow() - HostAhead;
            time.Advance(RoundTrips.TryDequeue(out var next) ? next : RoundTrip);
            return new(now);
        }

        public ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct) => inner.BeginTransactionAsync(ct);

        public ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct) => inner.ClaimOutboxAsync(claim, ct);

        public ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct) => inner.MarkSentAsync(messageIds, fence, ct);

        public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct) => inner.ReleaseOutboxAsync(messageIds, fence, failure, ct);

        public ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct) => inner.PurgeSagasAsync(maxRecords, ct);
    }
}
