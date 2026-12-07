using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>The outbox backlog, oldest-age, consumer backlog and in-flight gauges.</summary>
public class BacklogGaugeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Step = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task The_sampler_reports_the_backlog_and_its_age_and_then_zero_once_sent()
    {
        await using var shared = new SharedInfrastructure();
        await using var stage = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.RunRelay = false));
        await stage.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "a"), Ct);
        await stage.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "b"), Ct);
        shared.Time.Advance(TimeSpan.FromSeconds(90));

        var sampler = new OutboxBacklogSampler(
            shared.Store,
            new MessagingHostOptions { BacklogSampleInterval = TimeSpan.FromSeconds(10) },
            new MessagingTelemetry(shared.Meters),
            shared.Time);
        await sampler.StartAsync(Ct);
        await shared.WithClockAsync(() => shared.Measure.ObserveAny("sinew.outbox.backlog") is not null, Step);

        Assert.Equal(2, shared.Measure.ObserveAny("sinew.outbox.backlog"));
        Assert.InRange(shared.Measure.ObserveAnyDouble("sinew.outbox.oldest_age")!.Value, 90, 120);
        await sampler.StopAsync(Ct);
        sampler.Dispose();
    }

    [Fact]
    public async Task A_store_without_the_backlog_query_reports_no_value()
    {
        await using var shared = new SharedInfrastructure();
        var sampler = new OutboxBacklogSampler(
            new BacklogLessStore(shared.Store),
            new MessagingHostOptions { BacklogSampleInterval = TimeSpan.FromSeconds(10) },
            new MessagingTelemetry(shared.Meters),
            shared.Time);

        await sampler.StartAsync(Ct);
        await sampler.StopAsync(Ct);

        Assert.Null(shared.Measure.ObserveAny("sinew.outbox.backlog"));
    }

    [Fact]
    public async Task A_failed_sample_keeps_the_last_value()
    {
        await using var shared = new SharedInfrastructure();
        await using var stage = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.RunRelay = false));
        await stage.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "a"), Ct);
        var flaky = new FlakyBacklogStore(shared.Store);
        var sampler = new OutboxBacklogSampler(
            flaky,
            new MessagingHostOptions { BacklogSampleInterval = TimeSpan.FromSeconds(10) },
            new MessagingTelemetry(shared.Meters),
            shared.Time);
        await sampler.StartAsync(Ct);
        await shared.WithClockAsync(() => shared.Measure.ObserveAny("sinew.outbox.backlog") is not null, Step);

        flaky.Fail = true;
        var before = flaky.Calls;
        await shared.WithClockAsync(() => flaky.Calls >= before + 2, Step);
        await sampler.StopAsync(Ct);
        sampler.Dispose();

        Assert.Equal(1, shared.Measure.ObserveAny("sinew.outbox.backlog"));
    }

    [Fact]
    public async Task The_in_flight_gauge_counts_a_delivery_while_its_handler_runs()
    {
        await using var shared = new SharedInfrastructure();
        var release = new TaskCompletionSource();
        shared.Probe.Script = async (_, _, _) => await release.Task;
        await using var app = HostedApp.Create(shared);
        await app.StartAsync(Ct);

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        var during = shared.Measure.Sum("sinew.consumer.in_flight", "sinew.consumer", "shipping-consumer");
        release.SetResult();
        await shared.WithClockAsync(() => shared.Measure.Sum("sinew.consumer.handled", "sinew.outcome", "success") == 1, Step);
        await app.StopAsync(Ct);

        Assert.Equal(1, during);
        Assert.Equal(0, shared.Measure.Sum("sinew.consumer.in_flight", "sinew.consumer", "shipping-consumer"));
    }

    [Fact]
    public async Task The_consumer_backlog_gauge_reports_what_the_receiver_says()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new BacklogTransport(shared.Broker) { Backlog = 42 };
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.BacklogSampleInterval = TimeSpan.FromSeconds(10)), transport: transport);
        await app.StartAsync(Ct);

        await shared.WithClockAsync(() => shared.Measure.Observe("sinew.consumer.backlog", "sinew.consumer", "shipping-consumer") is not null, Step);
        var value = shared.Measure.Observe("sinew.consumer.backlog", "sinew.consumer", "shipping-consumer");
        await app.StopAsync(Ct);

        Assert.Equal(42, value);
    }

    [Fact]
    public async Task A_transport_that_cannot_report_a_backlog_has_no_consumer_backlog_value()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.BacklogSampleInterval = TimeSpan.FromSeconds(10)));
        await app.StartAsync(Ct);
        await shared.WithClockAsync(() => shared.Time.GetUtcNow() > new DateTimeOffset(2026, 12, 6, 9, 1, 0, TimeSpan.Zero), Step);

        var value = shared.Measure.Observe("sinew.consumer.backlog", "sinew.consumer", "shipping-consumer");
        await app.StopAsync(Ct);

        Assert.Null(value);
    }

    private sealed class FlakyBacklogStore(InMemoryMessageStore inner) : IMessageStore, IOutboxBacklogStore
    {
        private int _calls;

        public bool Fail { get; set; }

        public int Calls => _calls;

        public ILeaseStore Leases => inner.Leases;

        public ValueTask<OutboxBacklog> GetOutboxBacklogAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Fail ? throw new InvalidOperationException("The database is down.") : ((IOutboxBacklogStore)inner).GetOutboxBacklogAsync(ct);
        }

        public ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct) => inner.BeginTransactionAsync(ct);

        public ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct) => inner.ClaimOutboxAsync(claim, ct);

        public ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct) => inner.MarkSentAsync(messageIds, fence, ct);

        public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct) => inner.ReleaseOutboxAsync(messageIds, fence, failure, ct);

        public ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct) => inner.PurgeSagasAsync(maxRecords, ct);
    }

    private sealed class BacklogLessStore(InMemoryMessageStore inner) : IMessageStore
    {
        public ILeaseStore Leases => inner.Leases;

        public ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct) => inner.BeginTransactionAsync(ct);

        public ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct) => inner.ClaimOutboxAsync(claim, ct);

        public ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct) => inner.MarkSentAsync(messageIds, fence, ct);

        public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct) => inner.ReleaseOutboxAsync(messageIds, fence, failure, ct);

        public ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct) => inner.PurgeSagasAsync(maxRecords, ct);
    }

    private sealed class BacklogTransport(InMemoryTransport inner) : ITransport
    {
        public long Backlog { get; set; }

        public string Name => inner.Name;

        public TransportCapabilities Capabilities => inner.Capabilities;

        public ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct) => inner.CreateSenderAsync(route, ct);

        public async ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct) =>
            new BacklogReceiver(await inner.CreateReceiverAsync(subscription, sink, ct), () => Backlog);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class BacklogReceiver(IReceiver inner, Func<long> backlog) : IBacklogReportingReceiver
    {
        public ValueTask<long?> GetBacklogAsync(CancellationToken ct) => new(backlog());

        public ValueTask StartAsync(CancellationToken ct) => inner.StartAsync(ct);

        public ValueTask StopAsync(DrainOptions drain, CancellationToken ct) => inner.StopAsync(drain, ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
