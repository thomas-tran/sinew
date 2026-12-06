using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging.Tests.Publishing;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>The relay and consumer instruments that are cheap to record: durations, batch size, latency and resends.</summary>
public class MetricsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task PublishShippedAsync(OutboxApp app)
    {
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);
        using (app.Transactions.Use(transaction))
        {
            await app.Dispatcher.PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), Ct);
        }

        await transaction.CommitAsync(Ct);
    }

    [Fact]
    public async Task Relay_send_records_the_batch_size_the_send_duration_and_the_time_since_staging()
    {
        await using var app = OutboxApp.Create();
        await app.ListenAsync("shipping");
        await PublishShippedAsync(app);
        await PublishShippedAsync(app);
        app.Time.Advance(TimeSpan.FromSeconds(5));
        app.Transport.AfterSend = _ =>
        {
            app.Time.Advance(TimeSpan.FromSeconds(2));
            return default;
        };

        await app.Relay.RunOnceAsync(Ct);

        Assert.Equal([2L], app.Measure.RecordedCounts("sinew.relay.batch.size"));
        Assert.Equal([2.0], app.Measure.Recorded("sinew.relay.send.duration"));
        // Staged 7 seconds (fake time) before the broker accepted it: the age is measured from staging, not from commit.
        Assert.Equal([7.0, 7.0], app.Measure.Recorded("sinew.relay.latency").Order().ToArray());
    }

    [Fact]
    public async Task Row_sent_after_an_earlier_failed_attempt_is_counted_as_resent()
    {
        await using var app = OutboxApp.Create();
        await app.ListenAsync("shipping");
        await PublishShippedAsync(app);
        app.Transport.BeforeSend = _ => new InvalidOperationException("broker down");
        await app.Relay.RunOnceAsync(Ct);
        app.Transport.BeforeSend = null;
        app.Time.Advance(TimeSpan.FromMinutes(1));

        await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(1, app.Measure.Sum("sinew.relay.resent"));
    }

    [Fact]
    public async Task First_successful_send_is_not_counted_as_resent()
    {
        await using var app = OutboxApp.Create();
        await app.ListenAsync("shipping");
        await PublishShippedAsync(app);

        await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(0, app.Measure.Sum("sinew.relay.resent"));
    }

    [Fact]
    public async Task Consumer_records_handler_and_commit_duration_per_consumer_and_outcome()
    {
        await using var shared = new SharedInfrastructure();
        shared.Probe.Script = (_, _, _) =>
        {
            shared.Time.Advance(TimeSpan.FromMilliseconds(250));
            return default;
        };
        await using var app = HostedApp.Create(shared);
        await app.StartAsync(Ct);

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(() => shared.Measure.Sum("sinew.consumer.handled", "sinew.outcome", "success") == 1);
        await app.StopAsync(Ct);

        var recorded = shared.Measure.Recorded("sinew.consumer.duration", "sinew.consumer", "shipping-consumer");
        var duration = Assert.Single(recorded);
        Assert.True(duration >= 0.25, $"duration was {duration}");
    }
}
