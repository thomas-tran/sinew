using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Sinew.Messaging.Tests.Publishing;

namespace Sinew.Messaging.Tests.Hosting;

public class HealthCheckTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<HealthCheckResult> RunAsync(IHealthCheck check, CancellationToken? ct = null) =>
        await check.CheckHealthAsync(new HealthCheckContext { Registration = new HealthCheckRegistration("test", check, null, null) }, ct ?? Ct);

    [Fact]
    public async Task Relay_check_is_unhealthy_until_the_relay_has_completed_a_cycle()
    {
        await using var app = OutboxApp.Create();

        var result = await RunAsync(new OutboxRelayHealthCheck(app.Relay));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("has not completed a cycle", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Relay_check_is_healthy_after_a_cycle_and_reports_the_leases_it_holds()
    {
        await using var app = OutboxApp.Create();
        await app.Relay.RunOnceAsync(Ct);

        var result = await RunAsync(new OutboxRelayHealthCheck(app.Relay));

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(1, result.Data["leases_held"]);
        Assert.Equal(1, result.Data["shards"]);
    }

    [Fact]
    public async Task Relay_check_is_unhealthy_when_no_cycle_completed_within_the_lease_lifetime()
    {
        await using var app = OutboxApp.Create();
        await app.Relay.RunOnceAsync(Ct);

        // After the lease TTL (30 s by default) any lease the relay held has lapsed, so a silent relay is not sending.
        app.Time.Advance(TimeSpan.FromSeconds(31));
        var result = await RunAsync(new OutboxRelayHealthCheck(app.Relay));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("stalled", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Relay_check_is_degraded_while_a_shard_backs_off_after_a_failed_send()
    {
        await using var app = OutboxApp.Create();
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);
        using (app.Transactions.Use(transaction))
        {
            await app.Dispatcher.PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), Ct);
        }

        await transaction.CommitAsync(Ct);
        app.Transport.BeforeSend = _ => new InvalidOperationException("broker down");
        await app.Relay.RunOnceAsync(Ct);

        var result = await RunAsync(new OutboxRelayHealthCheck(app.Relay));

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Equal(1, result.Data["shards_backing_off"]);
    }

    [Fact]
    public async Task Relay_without_leases_because_another_instance_holds_them_is_healthy_standby()
    {
        await using var app = OutboxApp.Create();
        await app.Relay.RunOnceAsync(Ct);
        var standby = app.CreateRelay("standby");
        await standby.RunOnceAsync(Ct);

        var result = await RunAsync(new OutboxRelayHealthCheck(standby));

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(0, result.Data["leases_held"]);
        Assert.Contains("standby", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Relay_check_is_unhealthy_while_the_hosted_relay_cannot_reach_the_store()
    {
        await using var shared = new SharedInfrastructure();
        var store = new KillableStore(shared.Store);
        await using var app = HostedApp.Create(shared, store: store, subscribe: false, configure: messaging => messaging.UseHost(host => host.RunReceivers = false));
        await app.StartAsync(Ct);
        await shared.WithClockAsync(() => app.Relay.GetStatus().LastCycleCompletedAt is not null);

        store.Kill();
        await shared.WithClockAsync(() => app.Relay.GetStatus().ConsecutiveCycleFailures > 0);
        var result = await RunAsync(new OutboxRelayHealthCheck(app.Relay));
        await app.StopAsync(Ct);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("failing", result.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Store_check_is_healthy_when_a_transaction_can_be_opened()
    {
        await using var shared = new SharedInfrastructure();

        var result = await RunAsync(new MessageStoreHealthCheck(shared.Store));

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task Store_check_is_unhealthy_and_names_the_failure_when_the_store_is_unreachable()
    {
        await using var shared = new SharedInfrastructure();
        var store = new KillableStore(shared.Store);
        store.Kill();

        var result = await RunAsync(new MessageStoreHealthCheck(store));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.IsType<InvalidOperationException>(result.Exception);
    }

    [Fact]
    public async Task Store_check_lets_cancellation_through_so_the_health_check_timeout_applies()
    {
        await using var shared = new SharedInfrastructure();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await RunAsync(new MessageStoreHealthCheck(new CancelAwareStore(shared.Store)), cancelled.Token));
    }

    [Fact]
    public async Task Both_checks_register_with_AddCheck_and_run_through_the_health_check_service()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(
            shared,
            services: services => services.AddHealthChecks()
                .AddCheck<OutboxRelayHealthCheck>("sinew-relay")
                .AddCheck<MessageStoreHealthCheck>("sinew-store"));
        await app.StartAsync(Ct);
        await shared.WithClockAsync(() => app.Relay.GetStatus().LastCycleCompletedAt is not null);

        var report = await app.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(Ct);
        await app.StopAsync(Ct);

        Assert.Equal(HealthStatus.Healthy, report.Status);
        Assert.Contains("sinew-relay", report.Entries.Keys);
        Assert.Contains("sinew-store", report.Entries.Keys);
    }

    /// <summary>Honours the token the way a database driver does: a cancelled token throws before any work.</summary>
    private sealed class CancelAwareStore(IMessageStore inner) : IMessageStore
    {
        public ILeaseStore Leases => inner.Leases;

        public ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return inner.BeginTransactionAsync(ct);
        }

        public ValueTask<System.Collections.Generic.IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct) => inner.ClaimOutboxAsync(claim, ct);

        public ValueTask<int> MarkSentAsync(System.Collections.Generic.IReadOnlyList<string> messageIds, long fence, CancellationToken ct) => inner.MarkSentAsync(messageIds, fence, ct);

        public ValueTask<int> ReleaseOutboxAsync(System.Collections.Generic.IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct) =>
            inner.ReleaseOutboxAsync(messageIds, fence, failure, ct);

        public ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct) => inner.PurgeSagasAsync(maxRecords, ct);
    }
}
