using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>
/// Graceful shutdown drains in-flight messages; a host that dies mid-processing is replaced by another that takes over its relay
/// leases and its unfinished messages. The guarantee under test: no message is lost and the inbox keeps every handler to one effect.
/// </summary>
public class ShutdownAndTakeoverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Waits until cancelled. Stands for a handler that is still working when its host goes away.</summary>
    private static async ValueTask NeverFinishAsync(CancellationToken ct) => await new TaskCompletionSource().Task.WaitAsync(ct);

    [Fact]
    public async Task Graceful_stop_waits_for_the_in_flight_handler_and_the_message_is_not_redelivered()
    {
        await using var shared = new SharedInfrastructure();
        var release = new TaskCompletionSource();
        shared.Probe.Script = async (_, _, _) => await release.Task;
        await using var first = HostedApp.Create(shared);
        await first.StartAsync(Ct);
        await first.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));

        var stopping = first.StopAsync(Ct);
        await Task.Yield();
        var stoppedEarly = stopping.IsCompleted;
        release.SetResult();
        await stopping;

        Assert.False(stoppedEarly);
        Assert.Single(shared.Probe.Completed);

        // A second host proves the message was settled: only the marker that follows it is delivered.
        await using var second = HostedApp.Create(shared);
        await second.StartAsync(Ct);
        await second.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(() => shared.Probe.Completed.Count == 2);
        await second.StopAsync(Ct);
        Assert.Equal(2, shared.Probe.Entered.Count);
    }

    [Fact]
    public async Task Stop_that_cannot_wait_cancels_the_handler_and_another_host_handles_the_message_once()
    {
        await using var shared = new SharedInfrastructure();
        var blocked = 0;
        shared.Probe.Script = async (_, _, ct) =>
        {
            if (Interlocked.Exchange(ref blocked, 1) == 0)
            {
                await NeverFinishAsync(ct);
            }
        };
        await using var first = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.ShutdownTimeout = TimeSpan.Zero));
        await first.StartAsync(Ct);
        await first.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));

        await first.StopAsync(Ct);
        await using var second = HostedApp.Create(shared);
        await second.StartAsync(Ct);
        await shared.WithClockAsync(() => shared.Probe.Completed.Count == 1);
        await second.StopAsync(Ct);

        Assert.Equal(2, shared.Probe.Entered.Count);
        Assert.Empty(shared.Broker.Rejected);
    }

    [Fact]
    public async Task Stop_whose_token_runs_out_while_draining_still_cancels_the_handler_and_disposes_the_receiver()
    {
        await using var shared = new SharedInfrastructure();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        shared.Probe.Script = async (_, _, ct) =>
        {
            try
            {
                await NeverFinishAsync(ct);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        };
        await using var app = HostedApp.Create(shared);
        await app.StartAsync(Ct);
        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        var receivers = app.Services.GetServices<IHostedService>().OfType<ReceiverHostedService>().Single();
        using var hostStopped = new CancellationTokenSource();
        await hostStopped.CancelAsync();

        await receivers.StopAsync(hostStopped.Token);

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task Host_killed_mid_processing_is_replaced_by_another_and_every_message_is_handled_once()
    {
        await using var shared = new SharedInfrastructure();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        var blocked = 0;
        shared.Probe.Script = async (evt, _, ct) =>
        {
            if (evt.OrderId == second && Interlocked.Exchange(ref blocked, 1) == 0)
            {
                await NeverFinishAsync(ct);
            }
        };
        var dying = new KillableStore(shared.Store);
        await using var hostA = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.ShutdownTimeout = TimeSpan.Zero), store: dying);
        await hostA.StartAsync(Ct);
        await hostA.PublishAsync(new ShipmentBooked(first, "post"), Ct);
        await hostA.PublishAsync(new ShipmentBooked(second, "post"), Ct);
        await hostA.PublishAsync(new ShipmentBooked(third, "post"), Ct);
        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(2, Ct));

        dying.Kill();
        await hostA.StopAsync(Ct);
        await using var hostB = HostedApp.Create(shared);
        await hostB.StartAsync(Ct);
        await shared.WithClockAsync(() => shared.Probe.Completed.Count == 3);
        await hostB.StopAsync(Ct);

        Assert.Equal(3, shared.Probe.Completed.Count);
        Assert.Equal(new HashSet<Guid> { first, second, third }, shared.Probe.Completed.ToHashSet());
        Assert.Empty(shared.Broker.Rejected);
    }

    [Fact]
    public async Task Relay_host_killed_after_send_and_before_mark_is_replaced_when_its_lease_expires_and_the_inbox_removes_the_duplicate()
    {
        await using var shared = new SharedInfrastructure();
        var dying = new KillableStore(shared.Store);
        var sent = new TaskCompletionSource();
        var transport = new FaultyTransport(shared.Broker)
        {
            AfterSend = _ =>
            {
                // The broker has the message; the process dies before it can record that.
                dying.Kill();
                sent.TrySetResult();
                return default;
            },
        };
        await using var hostA = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.RunReceivers = false), store: dying, transport: transport, subscribe: false);
        await hostA.StartAsync(Ct);
        await hostA.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(sent.Task);
        await hostA.StopAsync(Ct);

        await using var hostB = HostedApp.Create(shared);
        await hostB.StartAsync(Ct);
        await shared.WithClockAsync(() => shared.Measure.Sum("sinew.duplicates") == 1);
        await hostB.StopAsync(Ct);

        Assert.Single(shared.Probe.Completed);
        Assert.Empty(await ConsumerHostTests.ClaimAllAsync(shared.Store));
    }

    [Fact]
    public async Task Graceful_stop_lets_the_relay_finish_the_batch_it_is_sending_and_releases_its_lease()
    {
        await using var shared = new SharedInfrastructure();
        var sending = new TaskCompletionSource();
        var finishSend = new TaskCompletionSource();
        var transport = new FaultyTransport(shared.Broker)
        {
            AfterSend = async _ =>
            {
                sending.TrySetResult();
                await finishSend.Task;
            },
        };
        await using var host = HostedApp.Create(shared, messaging => messaging.UseHost(h => h.RunReceivers = false), transport: transport, subscribe: false);
        await host.StartAsync(Ct);
        await host.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(sending.Task);

        var stopping = host.StopAsync(Ct);
        await Task.Yield();
        var stoppedEarly = stopping.IsCompleted;
        finishSend.SetResult();
        await stopping;

        Assert.False(stoppedEarly);
        Assert.Empty(await ConsumerHostTests.ClaimAllAsync(shared.Store));
        Assert.NotNull(await shared.Store.Leases.TryAcquireAsync("relay:0", "someone-else", TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task Second_relay_host_takes_over_the_lease_of_a_host_that_stopped_cleanly()
    {
        await using var shared = new SharedInfrastructure();
        await using var hostA = HostedApp.Create(shared, messaging => messaging.UseHost(h => h.RunReceivers = false), subscribe: false);
        await hostA.StartAsync(Ct);
        await hostA.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        var collected = new CollectingSink();
        await using var listener = await shared.Broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "probe", Source = "shipping", MaxInFlight = 1 }, collected, Ct);
        await listener.StartAsync(Ct);
        await shared.WithClockAsync(collected.NextAsync());
        await hostA.StopAsync(Ct);

        await using var hostB = HostedApp.Create(shared, messaging => messaging.UseHost(h => h.RunReceivers = false), subscribe: false);
        await hostB.StartAsync(Ct);
        await hostB.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(collected.NextAsync());
        await hostB.StopAsync(Ct);

        Assert.Equal(2, collected.Deliveries.Count);
    }
}

/// <summary>
/// A store a test can kill. After <see cref="Kill"/> nothing this process does reaches the database: no mark, no release, no lease
/// release. That is what a crashed process leaves behind: claimed rows and a lease that only time clears.
/// </summary>
internal sealed class KillableStore : IMessageStore
{
    private readonly IMessageStore _inner;
    private volatile bool _dead;

    public KillableStore(IMessageStore inner)
    {
        _inner = inner;
        Leases = new KillableLeases(inner.Leases, this);
    }

    public bool IsDead => _dead;

    public void Kill() => _dead = true;

    /// <summary>What every call throws once the store is dead. A test sets it to put a known text in the exception.</summary>
    public Exception DeathCause { get; set; } = new InvalidOperationException("The process is dead.");

    public ILeaseStore Leases { get; }

    public ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct) => Alive(() => _inner.BeginTransactionAsync(ct));

    public ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct) => Alive(() => _inner.ClaimOutboxAsync(claim, ct));

    public ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct) => Alive(() => _inner.MarkSentAsync(messageIds, fence, ct));

    public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct) =>
        _dead ? new ValueTask<int>(0) : _inner.ReleaseOutboxAsync(messageIds, fence, failure, ct);

    public ValueTask<int> MarkSentAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, CancellationToken ct) => Alive(() => _inner.MarkSentAsync(rows, fence, ct));

    public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<ClaimedOutboxMessage> rows, long fence, string failure, CancellationToken ct) =>
        _dead ? new ValueTask<int>(0) : _inner.ReleaseOutboxAsync(rows, fence, failure, ct);

    public ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct) => Alive(() => _inner.PurgeSagasAsync(maxRecords, ct));

    internal ValueTask<T> Alive<T>(Func<ValueTask<T>> call) =>
        _dead ? ValueTask.FromException<T>(DeathCause) : call();

    private sealed class KillableLeases(ILeaseStore leases, KillableStore owner) : ILeaseStore
    {
        public ValueTask<Lease?> TryAcquireAsync(string resource, string holder, TimeSpan ttl, CancellationToken ct) =>
            owner.Alive(() => leases.TryAcquireAsync(resource, holder, ttl, ct));

        public ValueTask<Lease?> RenewAsync(Lease lease, TimeSpan ttl, CancellationToken ct) =>
            owner.Alive(() => leases.RenewAsync(lease, ttl, ct));

        public ValueTask ReleaseAsync(Lease lease, CancellationToken ct) =>
            owner.IsDead ? default : leases.ReleaseAsync(lease, ct);
    }
}
