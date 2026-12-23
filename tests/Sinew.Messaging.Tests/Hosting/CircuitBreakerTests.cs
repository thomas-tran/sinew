using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>A subscription whose handlers keep failing stops receiving for a while, and starts again on its own.</summary>
public class CircuitBreakerTests
{
    private const string Consumer = "guarded-consumer";

    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(100);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void It_opens_when_enough_deliveries_failed()
    {
        var breaker = Breaker(new CircuitBreakerOptions { FailureRatio = 0.5, MinimumDeliveries = 4 });
        breaker.RecordSuccess();
        breaker.RecordSuccess();
        breaker.RecordFailure(new TimeoutException());
        Assert.False(breaker.Opened.IsCompleted);

        breaker.RecordFailure(new TimeoutException());

        Assert.True(breaker.Opened.IsCompleted);
    }

    [Fact]
    public void Fewer_deliveries_than_the_minimum_never_open_it()
    {
        var breaker = Breaker(new CircuitBreakerOptions { MinimumDeliveries = 5 });

        Fail(breaker, 4);

        Assert.False(breaker.Opened.IsCompleted);
    }

    [Fact]
    public void Deliveries_older_than_the_sampling_duration_are_forgotten()
    {
        var time = new FakeTimeProvider();
        var breaker = Breaker(new CircuitBreakerOptions { MinimumDeliveries = 4, SamplingDuration = TimeSpan.FromSeconds(10) }, time);
        Fail(breaker, 3);
        time.Advance(TimeSpan.FromSeconds(11));

        breaker.RecordFailure(new TimeoutException());

        Assert.False(breaker.Opened.IsCompleted);
    }

    [Fact]
    public void Deliveries_within_the_sampling_duration_add_up_across_time()
    {
        var time = new FakeTimeProvider();
        var breaker = Breaker(new CircuitBreakerOptions { MinimumDeliveries = 4, SamplingDuration = TimeSpan.FromSeconds(10) }, time);
        for (var i = 0; i < 4; i++)
        {
            Assert.False(breaker.Opened.IsCompleted);
            breaker.RecordFailure(new TimeoutException());
            time.Advance(TimeSpan.FromSeconds(2));
        }

        Assert.True(breaker.Opened.IsCompleted);
    }

    [Fact]
    public void An_exception_that_does_not_count_is_left_out()
    {
        var breaker = Breaker(new CircuitBreakerOptions { MinimumDeliveries = 2, ShouldCount = ex => ex is TimeoutException });

        breaker.RecordFailure(new InvalidOperationException());
        breaker.RecordFailure(new InvalidOperationException());
        breaker.RecordFailure(new TimeoutException());
        Assert.False(breaker.Opened.IsCompleted);
        breaker.RecordFailure(new TimeoutException());

        Assert.True(breaker.Opened.IsCompleted);
    }

    [Fact]
    public void After_a_pause_one_failure_opens_it_again()
    {
        var breaker = Breaker(new CircuitBreakerOptions { MinimumDeliveries = 3 });
        Fail(breaker, 3);
        breaker.BeginTrial();
        Assert.False(breaker.Opened.IsCompleted);

        breaker.RecordFailure(new TimeoutException());

        Assert.True(breaker.Opened.IsCompleted);
    }

    [Fact]
    public void After_a_pause_one_success_closes_it_and_the_minimum_applies_again()
    {
        var breaker = Breaker(new CircuitBreakerOptions { MinimumDeliveries = 3 });
        Fail(breaker, 3);
        breaker.BeginTrial();

        breaker.RecordSuccess();
        breaker.RecordFailure(new TimeoutException());

        Assert.False(breaker.Opened.IsCompleted);
    }

    [Fact]
    public async Task Receiving_pauses_during_an_outage_and_resumes_after_it()
    {
        await using var shared = new SharedInfrastructure();
        var down = true;
        shared.Probe.Script = (_, _, _) => Volatile.Read(ref down) ? throw new TimeoutException("the database is down") : default;
        await using var app = Host(shared);
        await app.StartAsync(Ct);
        var check = new ReceiversHealthCheck(app.Services.GetRequiredService<ReceiverMonitor>());
        for (var i = 0; i < 3; i++)
        {
            await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        }

        await shared.WithClockAsync(() => Status(app).State == ReceiverState.Paused, Step);
        var enteredBefore = shared.Probe.Entered.Count;
        var resumeAt = shared.Time.GetUtcNow() + TimeSpan.FromMinutes(1);
        await shared.WithClockAsync(() => shared.Time.GetUtcNow() > resumeAt, TimeSpan.FromSeconds(1));
        var during = await check.CheckHealthAsync(new HealthCheckContext(), Ct);
        var enteredDuring = shared.Probe.Entered.Count;
        Volatile.Write(ref down, false);
        await shared.WithClockAsync(() => shared.Probe.Completed.Count == 3, TimeSpan.FromSeconds(1));
        await shared.WithClockAsync(() => Status(app).State == ReceiverState.Running, Step);
        var after = await check.CheckHealthAsync(new HealthCheckContext(), Ct);
        await app.StopAsync(Ct);

        Assert.Equal(enteredBefore, enteredDuring);
        Assert.Equal(HealthStatus.Degraded, during.Status);
        Assert.Contains(Consumer, during.Description, StringComparison.Ordinal);
        Assert.Equal(HealthStatus.Healthy, after.Status);
        Assert.Equal(0, Status(app).Restarts);
        Assert.Equal(1, shared.Measure.Sum("sinew.receiver.pauses", "sinew.consumer", Consumer));
    }

    [Fact]
    public async Task A_dependency_that_is_still_down_pauses_receiving_again()
    {
        await using var shared = new SharedInfrastructure();
        shared.Probe.Script = (_, _, _) => throw new TimeoutException("still down");
        await using var app = Host(shared);
        await app.StartAsync(Ct);
        for (var i = 0; i < 3; i++)
        {
            await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        }

        await shared.WithClockAsync(() => shared.Measure.Sum("sinew.receiver.pauses", "sinew.consumer", Consumer) >= 2, TimeSpan.FromSeconds(1));
        var entered = shared.Probe.Entered.Count;
        await app.StopAsync(Ct);

        // Three deliveries open it and one after the pause opens it again. The others may already be on their way before the receiver
        // has stopped, but each message is delivered at most once per run of the receiver.
        Assert.InRange(entered, 4, 6);
    }

    [Fact]
    public async Task A_stop_during_a_pause_does_not_wait_for_its_end()
    {
        await using var shared = new SharedInfrastructure();
        shared.Probe.Script = (_, _, _) => throw new TimeoutException("down");
        await using var app = Host(shared);
        await app.StartAsync(Ct);
        for (var i = 0; i < 3; i++)
        {
            await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        }

        await shared.WithClockAsync(() => Status(app).State == ReceiverState.Paused, Step);
        await app.StopAsync(Ct);

        Assert.Equal(ReceiverState.Stopped, Status(app).State);
    }

    [Fact]
    public async Task Without_a_circuit_breaker_failing_messages_keep_the_receiver_running()
    {
        await using var shared = new SharedInfrastructure();
        shared.Probe.Script = (_, _, _) => throw new TimeoutException("down");
        await using var app = Host(shared, breaker: null);
        await app.StartAsync(Ct);
        for (var i = 0; i < 3; i++)
        {
            await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        }

        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(9, Ct), TimeSpan.FromSeconds(1));
        var state = Status(app).State;
        await app.StopAsync(Ct);

        Assert.Equal(ReceiverState.Running, state);
    }

    [Theory]
    [InlineData(0.0, 1, 1, 1)]
    [InlineData(1.1, 1, 1, 1)]
    [InlineData(double.NaN, 1, 1, 1)]
    [InlineData(0.5, 0, 1, 1)]
    [InlineData(0.5, 1, 0, 1)]
    [InlineData(0.5, 1, 1, 0)]
    public void Settings_that_cannot_work_are_refused(double ratio, int minimum, int samplingSeconds, int breakSeconds)
    {
        var options = new CircuitBreakerOptions
        {
            FailureRatio = ratio,
            MinimumDeliveries = minimum,
            SamplingDuration = TimeSpan.FromSeconds(samplingSeconds),
            BreakDuration = TimeSpan.FromSeconds(breakSeconds),
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddSinewMessaging(
            messaging => messaging.Subscribe("shipping", Consumer, subscription => subscription.CircuitBreaker = options)));
    }

    private static HostedApp Host(SharedInfrastructure shared) =>
        Host(shared, new CircuitBreakerOptions { MinimumDeliveries = 3, BreakDuration = TimeSpan.FromMinutes(5) });

    private static HostedApp Host(SharedInfrastructure shared, CircuitBreakerOptions? breaker) =>
        HostedApp.Create(
            shared,
            messaging => messaging.Subscribe("shipping", Consumer, subscription =>
            {
                subscription.CircuitBreaker = breaker;
                subscription.MaxDeliveryAttempts = 10;
                subscription.RetryBaseDelay = TimeSpan.FromSeconds(30);
            }),
            subscribe: false);

    private static CircuitBreaker Breaker(CircuitBreakerOptions options, TimeProvider? time = null) => new(options, time ?? new FakeTimeProvider());

    private static void Fail(CircuitBreaker breaker, int times)
    {
        for (var i = 0; i < times; i++)
        {
            breaker.RecordFailure(new TimeoutException());
        }
    }

    private static ReceiverStatus Status(HostedApp app) =>
        app.Services.GetRequiredService<ReceiverMonitor>().Snapshot().Single();
}
