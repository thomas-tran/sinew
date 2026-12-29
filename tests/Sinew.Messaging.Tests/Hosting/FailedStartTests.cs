using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>
/// The generic host does not call <c>StopAsync</c> on the services that did start when a later one fails: it only disposes them. Disposal
/// alone must therefore end every background loop.
/// </summary>
public class FailedStartTests
{
    private const string Relay = "relay";
    private const string Backlog = "backlog";
    private const string Maintenance = "maintenance";
    private const string Retention = "retention";
    private const string Clock = "clock";
    private const string Recurring = "recurring";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HostedApp App(
        SharedInfrastructure shared,
        Func<Task> untilFailure,
        IMessageStore? store = null,
        ITransport? transport = null,
        LogCapture? logs = null,
        bool subscribe = false) =>
        HostedApp.Create(
            shared,
            messaging =>
            {
                messaging.Recurring("nightly", RecurringSchedule.Every(TimeSpan.FromHours(1)), new ShipmentBooked(Guid.Empty, "nightly"));
                messaging.UseHost(host => host.RunRecurring = true);
                messaging.UseRetention(retention => retention.SentOutbox = TimeSpan.FromDays(1));
            },
            store,
            transport,
            services =>
            {
                if (logs is not null)
                {
                    services.AddLogging(logging => logging.AddProvider(logs));
                }

                services.AddSingleton<IHostedService>(new FailingService(untilFailure));
            },
            subscribe);

    private static async Task FailToStartAsync(HostedApp app) =>
        Assert.Equal(FailingService.Message, (await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync(Ct))).Message);

    // On another thread, because the host disposes synchronously and a disposal that waits for a loop would hang the test.
    private static Task DisposeAsync(HostedApp app) => Task.Run(async () => await app.DisposeAsync(), Ct).WaitAsync(Guard, Ct);

    [Theory]
    [InlineData(Relay)]
    [InlineData(Backlog)]
    [InlineData(Maintenance)]
    [InlineData(Retention)]
    [InlineData(Clock)]
    [InlineData(Recurring)]
    public async Task A_loop_in_mid_cycle_is_cancelled_when_a_later_service_fails_to_start(string loop)
    {
        await using var shared = new SharedInfrastructure();
        var store = new HangingStore(shared.Store);
        var app = App(shared, () => store.Entered(loop), store);
        await FailToStartAsync(app);

        await DisposeAsync(app);

        await store.Cancelled(loop).WaitAsync(Guard, Ct);
    }

    [Fact]
    public async Task A_relay_cycle_that_outlives_the_disposal_ends_without_logging_a_failure()
    {
        await using var shared = new SharedInfrastructure();
        var store = new HangingStore(shared.Store) { HoldAfterCancel = true };
        using var logs = new LogCapture();
        var app = App(shared, () => store.Entered(Relay), store, logs: logs);
        await FailToStartAsync(app);

        await DisposeAsync(app);
        store.Resume();
        await store.LeaseReleased.WaitAsync(Guard, Ct);

        Assert.Empty(Problems(logs));
    }

    [Fact]
    public async Task An_idle_relay_ends_and_releases_its_lease_when_a_later_service_fails_to_start()
    {
        await using var shared = new SharedInfrastructure();
        var store = new HangingStore(shared.Store) { Hang = false };
        using var logs = new LogCapture();
        var app = App(shared, () => store.Entered(Relay), store, logs: logs);
        await FailToStartAsync(app);

        await DisposeAsync(app);
        await store.LeaseReleased.WaitAsync(Guard, Ct);

        Assert.Empty(Problems(logs));
    }

    [Fact]
    public async Task Receivers_are_stopped_and_disposed_when_a_later_service_fails_to_start()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new RecordingTransport(shared.Broker);
        var app = App(shared, () => Task.CompletedTask, transport: transport, subscribe: true);
        var monitor = app.Services.GetRequiredService<ReceiverMonitor>();
        await FailToStartAsync(app);

        await DisposeAsync(app);

        Assert.Equal((1, ReceiverState.Stopped), (Assert.Single(transport.Receivers).Disposals, Assert.Single(monitor.Snapshot()).State));
    }

    [Fact]
    public async Task A_receiver_that_fails_to_stop_does_not_fail_the_disposal()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new RecordingTransport(shared.Broker) { StopFailure = new InvalidOperationException("connection reset") };
        using var logs = new LogCapture();
        var app = App(shared, () => Task.CompletedTask, transport: transport, logs: logs, subscribe: true);
        await FailToStartAsync(app);

        await DisposeAsync(app);

        Assert.Equal((1, 1), (Assert.Single(transport.Receivers).Disposals, logs.With(322).Count));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Disposing_the_services_again_is_safe(bool stopFirst)
    {
        await using var shared = new SharedInfrastructure();
        var app = HostedApp.Create(shared, messaging => messaging.UseRetention(retention => retention.SentOutbox = TimeSpan.FromDays(1)));
        var services = app.Services.GetServices<IHostedService>().ToArray();
        await app.StartAsync(Ct);
        if (stopFirst)
        {
            await app.StopAsync(Ct);
        }

        await DisposeAsync(app);
        foreach (var service in services)
        {
            (service as IDisposable)?.Dispose();
            if (service is IAsyncDisposable asynchronous)
            {
                await asynchronous.DisposeAsync();
            }

            await service.StopAsync(Ct).WaitAsync(Guard, Ct);
        }

        Assert.Contains(services, service => service is RelayHostedService);
    }

    private static IEnumerable<string> Problems(LogCapture logs) =>
        logs.Lines.Where(line => line.Level >= LogLevel.Warning && line.Category.StartsWith("Sinew", StringComparison.Ordinal)).Select(line => line.Text);

    /// <summary>A service of the application, registered after the ones of Sinew, whose start fails.</summary>
    private sealed class FailingService(Func<Task> untilFailure) : IHostedService
    {
        public const string Message = "The start of this service fails.";

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await untilFailure().WaitAsync(Guard, cancellationToken);
            throw new InvalidOperationException(Message);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>The in-memory store, with one call per background loop that waits until its token is cancelled.</summary>
    private sealed class HangingStore : IMessageStore, IOutboxBacklogStore, IRetentionStore, IStoreClock
    {
        private readonly InMemoryMessageStore _inner;
        private readonly SignallingLeases _leases;
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _signals = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource _resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HangingStore(InMemoryMessageStore inner)
        {
            _inner = inner;
            _leases = new SignallingLeases(inner.Leases);
        }

        public bool Hang { get; init; } = true;

        /// <summary>Whether a cancelled call returns only after <see cref="Resume"/>, as a driver that is slow to cancel does.</summary>
        public bool HoldAfterCancel { get; init; }

        public ILeaseStore Leases => _leases;

        public Task LeaseReleased => _leases.Released.Task;

        public Task Entered(string loop) => Signal(loop + ":entered").Task;

        public Task Cancelled(string loop) => Signal(loop + ":cancelled").Task;

        public void Resume() => _resumed.TrySetResult();

        public async ValueTask<IStoreTransaction> BeginTransactionAsync(CancellationToken ct)
        {
            await HangAsync(Recurring, ct);
            return await _inner.BeginTransactionAsync(ct);
        }

        public async ValueTask<IReadOnlyList<ClaimedOutboxMessage>> ClaimOutboxAsync(OutboxClaim claim, CancellationToken ct)
        {
            await HangAsync(Relay, ct);
            return await _inner.ClaimOutboxAsync(claim, ct);
        }

        public async ValueTask<OutboxBacklog> GetOutboxBacklogAsync(CancellationToken ct)
        {
            await HangAsync(Backlog, ct);
            return await ((IOutboxBacklogStore)_inner).GetOutboxBacklogAsync(ct);
        }

        public async ValueTask<int> PurgeSagasAsync(int maxRecords, CancellationToken ct)
        {
            await HangAsync(Maintenance, ct);
            return await _inner.PurgeSagasAsync(maxRecords, ct);
        }

        public async ValueTask<int> DeleteSentOutboxAsync(TimeSpan minAge, int maxRows, CancellationToken ct)
        {
            await HangAsync(Retention, ct);
            return 0;
        }

        public async ValueTask<DateTimeOffset> GetStoreTimeAsync(CancellationToken ct)
        {
            await HangAsync(Clock, ct);
            return new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);
        }

        public ValueTask<int> DeleteInboxAsync(TimeSpan minAge, int maxRows, CancellationToken ct) => default;

        public ValueTask<int> DeleteResolvedQuarantineAsync(TimeSpan minAge, int maxRows, CancellationToken ct) => default;

        public ValueTask<int> DeleteExpiredReceiptsAsync(int maxRows, CancellationToken ct) => default;

        public ValueTask<int> MarkSentAsync(IReadOnlyList<string> messageIds, long fence, CancellationToken ct) => _inner.MarkSentAsync(messageIds, fence, ct);

        public ValueTask<int> ReleaseOutboxAsync(IReadOnlyList<string> messageIds, long fence, string failure, CancellationToken ct) => _inner.ReleaseOutboxAsync(messageIds, fence, failure, ct);

        private TaskCompletionSource Signal(string name) =>
            _signals.GetOrAdd(name, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        private async Task HangAsync(string loop, CancellationToken ct)
        {
            Signal(loop + ":entered").TrySetResult();
            if (!Hang)
            {
                return;
            }

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                Signal(loop + ":cancelled").TrySetResult();
                if (HoldAfterCancel)
                {
                    await _resumed.Task;
                }
            }
        }
    }

    private sealed class SignallingLeases(ILeaseStore inner) : ILeaseStore
    {
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<Lease?> TryAcquireAsync(string resource, string owner, TimeSpan ttl, CancellationToken ct) => inner.TryAcquireAsync(resource, owner, ttl, ct);

        public ValueTask<Lease?> RenewAsync(Lease lease, TimeSpan ttl, CancellationToken ct) => inner.RenewAsync(lease, ttl, ct);

        public async ValueTask ReleaseAsync(Lease lease, CancellationToken ct)
        {
            await inner.ReleaseAsync(lease, ct);
            Released.TrySetResult();
        }
    }

    private sealed class RecordingTransport(InMemoryTransport inner) : ITransport
    {
        public List<RecordingReceiver> Receivers { get; } = [];

        public Exception? StopFailure { get; init; }

        public string Name => inner.Name;

        public TransportCapabilities Capabilities => inner.Capabilities;

        public ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct) => inner.CreateSenderAsync(route, ct);

        public async ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct)
        {
            var receiver = new RecordingReceiver(await inner.CreateReceiverAsync(subscription, sink, ct), StopFailure);
            Receivers.Add(receiver);
            return receiver;
        }

        public ValueTask DisposeAsync() => default;
    }

    private sealed class RecordingReceiver(IReceiver inner, Exception? stopFailure) : IFaultReportingReceiver
    {
        public Task<Exception> Faulted { get; } = new TaskCompletionSource<Exception>().Task;

        public int Disposals { get; private set; }

        public ValueTask StartAsync(CancellationToken ct) => inner.StartAsync(ct);

        public ValueTask StopAsync(DrainOptions drain, CancellationToken ct) =>
            stopFailure is null ? inner.StopAsync(drain, ct) : ValueTask.FromException(stopFailure);

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return inner.DisposeAsync();
        }
    }
}
