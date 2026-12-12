using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>
/// A receiver whose delivery loop dies is replaced with backoff instead of leaving its consumer silent, and the health check and the
/// metrics say so. The transport here wraps the in-memory broker and can kill a receiver on demand or refuse to create a new one.
/// </summary>
public class ReceiverRestartTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(100);

    [Fact]
    public async Task A_receiver_that_died_is_replaced_and_delivers_again()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new FaultInjectingTransport(shared.Broker, shared.Time);
        await using var app = HostedApp.Create(shared, transport: transport);
        await app.StartAsync(Ct);
        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "first"), Ct);
        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));

        transport.Kill(new InvalidOperationException("connection reset"));
        await shared.WithClockAsync(() => Status(app).Restarts == 1 && Status(app).State == ReceiverState.Running, Step);
        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "second"), Ct);
        // The probe's wait consumes one signal per count, so the second delivery is one more signal, not two.
        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        await app.StopAsync(Ct);

        Assert.Equal(2, shared.Probe.Completed.Count);
        Assert.Equal(1, shared.Measure.Sum("sinew.receiver.restarts", "sinew.consumer", "shipping-consumer"));
        Assert.Contains("connection reset", Status(app).LastFault, StringComparison.Ordinal);
        Assert.NotNull(Status(app).LastFaultAt);
    }

    [Fact]
    public async Task The_dead_receiver_is_disposed_before_its_replacement_starts()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new FaultInjectingTransport(shared.Broker, shared.Time);
        await using var app = HostedApp.Create(shared, transport: transport);
        await app.StartAsync(Ct);

        transport.Kill(new InvalidOperationException("boom"));
        await shared.WithClockAsync(() => Status(app).Restarts == 1, Step);
        await app.StopAsync(Ct);

        Assert.True(transport.Receivers[0].Disposed);
        Assert.Equal(2, transport.Receivers.Count);
    }

    [Fact]
    public async Task Failed_replacements_wait_twice_as_long_each_time()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new FaultInjectingTransport(shared.Broker, shared.Time);
        await using var app = HostedApp.Create(shared, transport: transport);
        await app.StartAsync(Ct);
        transport.FailCreates = 2;
        transport.CreateAttempts.Clear();

        var faultedAt = shared.Time.GetUtcNow();
        transport.Kill(new InvalidOperationException("boom"));
        await shared.WithClockAsync(() => Status(app).Restarts == 1, Step);
        await app.StopAsync(Ct);

        // Waits of 1s, 2s and 4s: the attempts are at +1s, +3s and +7s on the fake clock, give or take one clock step.
        var gaps = transport.CreateAttempts.Select(t => t - faultedAt).ToArray();
        Assert.Equal(3, gaps.Length);
        AssertNear(TimeSpan.FromSeconds(1), gaps[0]);
        AssertNear(TimeSpan.FromSeconds(3), gaps[1]);
        AssertNear(TimeSpan.FromSeconds(7), gaps[2]);
    }

    [Fact]
    public async Task The_wait_stops_growing_at_the_maximum()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new FaultInjectingTransport(shared.Broker, shared.Time);
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host =>
        {
            host.ReceiverRestartMinDelay = TimeSpan.FromSeconds(1);
            host.ReceiverRestartMaxDelay = TimeSpan.FromSeconds(2);
        }), transport: transport);
        await app.StartAsync(Ct);
        transport.FailCreates = 3;
        transport.CreateAttempts.Clear();

        var faultedAt = shared.Time.GetUtcNow();
        transport.Kill(new InvalidOperationException("boom"));
        await shared.WithClockAsync(() => Status(app).Restarts == 1, Step);
        await app.StopAsync(Ct);

        // Waits of 1s, 2s, 2s, 2s.
        var gaps = transport.CreateAttempts.Select(t => t - faultedAt).ToArray();
        Assert.Equal(4, gaps.Length);
        AssertNear(TimeSpan.FromSeconds(7), gaps[3]);
    }

    [Fact]
    public async Task The_wait_starts_again_from_the_minimum_after_the_receiver_ran_long_enough()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new FaultInjectingTransport(shared.Broker, shared.Time);
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.ReceiverHealthyAfter = TimeSpan.FromSeconds(30)), transport: transport);
        await app.StartAsync(Ct);
        transport.Kill(new InvalidOperationException("one"));
        await shared.WithClockAsync(() => Status(app).Restarts == 1, Step);

        // The second restart would wait 2s if the first fault still counted; after 40s of running it waits 1s again.
        var healthyUntil = shared.Time.GetUtcNow() + TimeSpan.FromSeconds(40);
        await shared.WithClockAsync(() => shared.Time.GetUtcNow() > healthyUntil, TimeSpan.FromSeconds(1));
        transport.CreateAttempts.Clear();
        transport.Kill(new InvalidOperationException("two"));
        await shared.WithClockAsync(() => Status(app).Restarts == 2, Step);
        await app.StopAsync(Ct);

        // The gap is measured from when the host saw the fault, not from when the test killed the receiver: the test clock keeps
        // advancing while the host is scheduled, so on a loaded machine the host notices the fault several clock steps late.
        var gap = Assert.Single(transport.CreateAttempts) - Status(app).LastFaultAt!.Value;
        Assert.InRange(gap, TimeSpan.FromSeconds(1) - Step, TimeSpan.FromSeconds(1.5));
    }

    [Fact]
    public async Task The_wait_keeps_growing_when_the_receiver_dies_again_before_it_ran_long_enough()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new FaultInjectingTransport(shared.Broker, shared.Time);
        await using var app = HostedApp.Create(shared, transport: transport);
        await app.StartAsync(Ct);
        transport.Kill(new InvalidOperationException("one"));
        await shared.WithClockAsync(() => Status(app).Restarts == 1, Step);

        transport.CreateAttempts.Clear();
        transport.Kill(new InvalidOperationException("two"));
        await shared.WithClockAsync(() => Status(app).Restarts == 2, Step);
        await app.StopAsync(Ct);

        // Measured from the host's own record of the fault; see the note in the test above.
        var gap = Assert.Single(transport.CreateAttempts) - Status(app).LastFaultAt!.Value;
        Assert.InRange(gap, TimeSpan.FromSeconds(2) - Step, TimeSpan.FromSeconds(2.5));
    }

    [Fact]
    public async Task The_health_check_is_unhealthy_while_a_receiver_waits_for_its_replacement_and_healthy_after()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new FaultInjectingTransport(shared.Broker, shared.Time);
        await using var app = HostedApp.Create(shared, transport: transport);
        await app.StartAsync(Ct);
        transport.FailCreates = 1;
        var check = new ReceiversHealthCheck(app.Services.GetRequiredService<ReceiverMonitor>());
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(new HealthCheckContext(), Ct)).Status);

        transport.Kill(new InvalidOperationException("boom"));
        await shared.WithClockAsync(() => Status(app).State == ReceiverState.Restarting, Step);
        var during = await check.CheckHealthAsync(new HealthCheckContext(), Ct);
        await shared.WithClockAsync(() => Status(app).Restarts == 1, Step);
        var after = await check.CheckHealthAsync(new HealthCheckContext(), Ct);
        await app.StopAsync(Ct);

        Assert.Equal(HealthStatus.Unhealthy, during.Status);
        Assert.Contains("shipping-consumer", during.Description, StringComparison.Ordinal);
        Assert.Equal(HealthStatus.Healthy, after.Status);
    }

    [Fact]
    public async Task The_running_gauge_is_zero_while_a_receiver_is_down()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new FaultInjectingTransport(shared.Broker, shared.Time);
        await using var app = HostedApp.Create(shared, transport: transport);
        await app.StartAsync(Ct);
        transport.FailCreates = 1;
        Assert.Equal(1, shared.Measure.Observe("sinew.receiver.running", "sinew.consumer", "shipping-consumer"));

        transport.Kill(new InvalidOperationException("boom"));
        await shared.WithClockAsync(() => Status(app).State == ReceiverState.Restarting, Step);
        var down = shared.Measure.Observe("sinew.receiver.running", "sinew.consumer", "shipping-consumer");
        await shared.WithClockAsync(() => Status(app).Restarts == 1, Step);
        var up = shared.Measure.Observe("sinew.receiver.running", "sinew.consumer", "shipping-consumer");
        await app.StopAsync(Ct);

        Assert.Equal(0, down);
        Assert.Equal(1, up);
    }

    [Fact]
    public async Task A_stop_while_a_receiver_is_down_does_not_wait_for_the_replacement()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new FaultInjectingTransport(shared.Broker, shared.Time);
        await using var app = HostedApp.Create(shared, transport: transport);
        await app.StartAsync(Ct);
        transport.FailCreates = int.MaxValue;
        transport.Kill(new InvalidOperationException("boom"));
        await shared.WithClockAsync(() => Status(app).State == ReceiverState.Restarting, Step);

        await app.StopAsync(Ct);

        Assert.Equal(ReceiverState.Stopped, Status(app).State);
    }

    [Fact]
    public async Task A_receiver_that_fails_its_first_start_stops_the_host_from_starting()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new FaultInjectingTransport(shared.Broker, shared.Time) { FailCreates = 1 };
        await using var app = HostedApp.Create(shared, transport: transport);

        // A wrong queue name or credentials is a configuration error: retrying it would hide it.
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await app.StartAsync(Ct));
    }

    [Fact]
    public async Task A_receiver_that_cannot_report_faults_is_started_once()
    {
        await using var shared = new SharedInfrastructure();
        var transport = new FaultInjectingTransport(shared.Broker, shared.Time) { ReportFaults = false };
        await using var app = HostedApp.Create(shared, transport: transport);
        await app.StartAsync(Ct);
        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));

        await app.StopAsync(Ct);

        Assert.Equal(1, transport.Created);
        Assert.Equal(ReceiverState.Stopped, Status(app).State);
    }

    [Fact]
    public void Restart_delays_that_cannot_work_are_refused()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentOutOfRangeException>(() => services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.UseHost(host =>
            {
                host.ReceiverRestartMinDelay = TimeSpan.FromSeconds(10);
                host.ReceiverRestartMaxDelay = TimeSpan.FromSeconds(1);
            });
        }));
    }

    private static ReceiverStatus Status(HostedApp app) =>
        app.Services.GetRequiredService<ReceiverMonitor>().Snapshot().Single();

    private static void AssertNear(TimeSpan expected, TimeSpan actual) =>
        Assert.InRange(actual, expected - Step, expected + TimeSpan.FromSeconds(1));

    /// <summary>
    /// Wraps the in-memory broker. <see cref="Kill"/> stops the current receiver and reports the fault, as a transport whose loop crashed
    /// would; <see cref="FailCreates"/> makes the next creations throw, as a broker that is still down would.
    /// </summary>
    private sealed class StubReceiver : IFaultReportingReceiver
    {
        private readonly Task<Exception> _faulted = new TaskCompletionSource<Exception>().Task;

        public Task<Exception> Faulted
        {
            get
            {
                FaultedRead.TrySetResult();
                return FaultedOverride ?? _faulted;
            }
        }

        public Task<Exception>? FaultedOverride { get; init; }

        public TaskCompletionSource FaultedRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Exception? StopFailure { get; init; }

        public int Stops { get; private set; }

        public int Disposals { get; private set; }

        public ValueTask StartAsync(CancellationToken ct) => default;

        public ValueTask StopAsync(DrainOptions drain, CancellationToken ct)
        {
            Stops++;
            return StopFailure is null ? default : ValueTask.FromException(StopFailure);
        }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return default;
        }
    }

    private static SupervisedReceiver Supervise(StubReceiver receiver, TimeProvider time)
    {
        var telemetry = new MessagingTelemetry(null);
        return new SupervisedReceiver("stub", _ => new ValueTask<IReceiver>(receiver), new MessagingHostOptions(), new ReceiverMonitor(telemetry), telemetry, time, null);
    }

    [Fact]
    public async Task A_receiver_whose_stop_throws_is_still_disposed()
    {
        var receiver = new StubReceiver { StopFailure = new OperationCanceledException() };
        using var supervised = Supervise(receiver, new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
        await supervised.StartAsync(Ct);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await supervised.StopAsync(new DrainOptions(TimeSpan.Zero), Ct));

        Assert.Equal(1, receiver.Disposals);
    }

    [Fact]
    public async Task Stop_stops_and_disposes_the_receiver_when_supervision_ended_with_an_error()
    {
        var receiver = new StubReceiver { FaultedOverride = Task.FromException<Exception>(new InvalidOperationException("a receiver that breaks the Faulted contract")) };
        using var supervised = Supervise(receiver, new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
        await supervised.StartAsync(Ct);
        await receiver.FaultedRead.Task.WaitAsync(Ct);

        await supervised.StopAsync(new DrainOptions(TimeSpan.Zero), Ct);

        Assert.Equal((1, 1), (receiver.Stops, receiver.Disposals));
    }

    private sealed class FaultInjectingTransport(InMemoryTransport inner, TimeProvider time) : ITransport
    {
        private readonly object _gate = new();
        private int _created;

        public int Created => _created;

        public string Name => inner.Name;

        public TransportCapabilities Capabilities => inner.Capabilities;

        public int FailCreates { get; set; }

        public bool ReportFaults { get; set; } = true;

        public List<DateTimeOffset> CreateAttempts { get; } = [];

        public List<FaultingReceiver> Receivers { get; } = [];

        public ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct) => inner.CreateSenderAsync(route, ct);

        public async ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct)
        {
            lock (_gate)
            {
                CreateAttempts.Add(time.GetUtcNow());
                if (FailCreates > 0)
                {
                    FailCreates--;
                    throw new InvalidOperationException("The broker refused the connection.");
                }
            }

            var created = await inner.CreateReceiverAsync(subscription, sink, ct);
            Interlocked.Increment(ref _created);
            if (!ReportFaults)
            {
                return created;
            }

            var receiver = new FaultingReceiver(created);
            lock (_gate)
            {
                Receivers.Add(receiver);
            }

            return receiver;
        }

        public void Kill(Exception fault)
        {
            FaultingReceiver current;
            lock (_gate)
            {
                current = Receivers[^1];
            }

            current.Kill(fault);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FaultingReceiver : IFaultReportingReceiver
    {
        private readonly IReceiver _inner;
        private readonly TaskCompletionSource<Exception> _faulted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FaultingReceiver(IReceiver inner) => _inner = inner;

        public bool Disposed { get; private set; }

        public Task<Exception> Faulted => _faulted.Task;

        public ValueTask StartAsync(CancellationToken ct) => _inner.StartAsync(ct);

        public ValueTask StopAsync(DrainOptions drain, CancellationToken ct) => _inner.StopAsync(drain, ct);

        public async ValueTask DisposeAsync()
        {
            Disposed = true;
            await _inner.DisposeAsync();
        }

        public void Kill(Exception fault)
        {
            // The loop died: nothing is delivered any more, then the fault is reported.
            _inner.StopAsync(new DrainOptions(TimeSpan.Zero), CancellationToken.None).AsTask().GetAwaiter().GetResult();
            _faulted.TrySetResult(fault);
        }
    }
}
