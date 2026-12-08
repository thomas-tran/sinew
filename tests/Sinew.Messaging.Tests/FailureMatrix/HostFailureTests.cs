using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sinew.Messaging.Tests.Batching;
using Sinew.Messaging.Tests.Hosting;

namespace Sinew.Messaging.Tests.FailureMatrix;

/// <summary>
/// Host rows of the failure matrix: the hosted relay and receivers under a store outage, and a host that stops in the middle of a
/// batch or of an ordered key. Two hosts share one store and one broker, as two processes of one service do.
/// </summary>
public class HostFailureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async ValueTask NeverFinishAsync(CancellationToken ct) => await new TaskCompletionSource().Task.WaitAsync(ct);

    [Fact]
    public async Task Store_outage_while_staging_fails_the_publish_to_the_caller_and_stages_nothing()
    {
        await using var shared = new SharedInfrastructure();
        var store = new FaultInjectingStore(shared.Store);
        await using var app = HostedApp.Create(shared, store: store, subscribe: false);
        store.FailNext(StoreOperation.Stage);

        await Assert.ThrowsAsync<System.IO.IOException>(async () => await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct));

        Assert.Empty(await ConsumerHostTests.ClaimAllAsync(shared.Store));
    }

    [Fact]
    public async Task Store_outage_while_the_relay_marks_rows_sent_is_logged_and_the_resend_is_absorbed_by_the_inbox()
    {
        using var logs = new LogCapture();
        await using var shared = new SharedInfrastructure();
        var store = new FaultInjectingStore(shared.Store);
        store.FailNext(StoreOperation.MarkSent);
        await using var app = HostedApp.Create(shared, store: store, services: s => s.AddLogging(b => b.AddProvider(logs)));
        await app.StartAsync(Ct);

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);

        // The first copy reached the broker and was handled. The mark failed, so the row stays claimed until the claim lapses; the relay
        // then sends the same message ID again and the inbox turns it into a duplicate.
        await shared.WithClockAsync(() => shared.Measure.Sum("sinew.duplicates", "sinew.layer", "consumer") == 1);
        await shared.WithClockAsync(() => store.Calls(StoreOperation.MarkSent) >= 2);
        await app.StopAsync(Ct);

        Assert.Single(shared.Probe.Completed);
        Assert.Empty(await ConsumerHostTests.ClaimAllAsync(shared.Store));
        Assert.Empty(shared.Broker.Rejected);
        var failure = Assert.Single(logs.With(101));
        Assert.Equal(LogLevel.Error, failure.Level);
        Assert.Equal(nameof(System.IO.IOException), failure.ExceptionType);
    }

    [Fact]
    public async Task A_host_that_stops_in_the_middle_of_a_batch_commits_nothing_and_the_next_host_handles_the_whole_batch()
    {
        await using var shared = new SharedInfrastructure();
        var probe = new BatchProbe();
        var blocked = 0;
        probe.Script = async (_, ct) =>
        {
            if (Interlocked.Exchange(ref blocked, 1) == 0)
            {
                await NeverFinishAsync(ct);
            }
        };
        await using var first = BatchApp(shared, probe, messaging => messaging.UseHost(host => host.ShutdownTimeout = TimeSpan.Zero));
        await first.StartAsync(Ct);
        foreach (var carrier in new[] { "a", "b" })
        {
            await StageAsync(first, carrier);
        }

        await shared.WithClockAsync(probe.NextAsync(Ct));
        await first.StopAsync(Ct);

        // If the stopped batch had committed, the second host would see two duplicates and never call its handler.
        await using var second = BatchApp(shared, probe);
        await second.StartAsync(Ct);
        var replayed = await shared.WithClockAsync(probe.NextAsync(Ct));
        await shared.WithClockAsync(() => shared.Broker.Settlements.Count(s => s.Kind == SettlementKind.Complete) == 2);
        await second.StopAsync(Ct);

        Assert.Equal(["a", "b"], replayed.Carriers);
        Assert.Equal(0, shared.Measure.Sum("sinew.duplicates"));
        Assert.Empty(shared.Broker.Rejected);
    }

    [Fact]
    public async Task A_host_that_stops_in_the_middle_of_an_ordered_key_hands_the_key_on_without_reordering_or_repeating_a_commit()
    {
        await using var shared = new SharedInfrastructure();
        var committed = new ConcurrentQueue<string>();
        var blocked = 0;
        shared.Probe.Script = async (evt, _, ct) =>
        {
            if (evt.Carrier == "a" && Interlocked.Exchange(ref blocked, 1) == 0)
            {
                await NeverFinishAsync(ct);
            }

            committed.Enqueue(evt.Carrier);
        };
        var order = Guid.NewGuid();
        await using var first = OrderedApp(shared, messaging => messaging.UseHost(host => host.ShutdownTimeout = TimeSpan.Zero));
        await first.StartAsync(Ct);
        foreach (var carrier in new[] { "a", "b", "c" })
        {
            await StageAsync(first, order, carrier);
        }

        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        await first.StopAsync(Ct);
        await using var second = OrderedApp(shared);
        await second.StartAsync(Ct);
        await shared.WithClockAsync(() => committed.Count == 3);
        await second.StopAsync(Ct);

        Assert.Equal(["a", "b", "c"], committed.ToArray());
        Assert.Empty(shared.Broker.Rejected);
    }

    private static HostedApp BatchApp(SharedInfrastructure shared, BatchProbe probe, Action<SinewMessagingBuilder>? configure = null) =>
        HostedApp.Create(
            shared,
            messaging =>
            {
                messaging.SubscribeBatch<ShipmentBooked>("shipping", "shipping-batch", batch => batch.MaxSize = 2);
                configure?.Invoke(messaging);
            },
            services: services =>
            {
                services.AddSingleton(probe);
                services.AddScoped<IBatchHandler<ShipmentBooked>, ShipmentBatchHandler>();
            },
            subscribe: false);

    private static HostedApp OrderedApp(SharedInfrastructure shared, Action<SinewMessagingBuilder>? configure = null) =>
        HostedApp.Create(
            shared,
            messaging =>
            {
                messaging.Subscribe("shipping", "shipping-ordered", options =>
                {
                    options.OrderedByKey = true;
                    options.MaxInFlight = 4;
                });
                configure?.Invoke(messaging);
            },
            subscribe: false);

    private static Task StageAsync(HostedApp app, string carrier) => StageAsync(app, Guid.NewGuid(), carrier);

    private static async Task StageAsync(HostedApp app, Guid order, string carrier)
    {
        var stager = app.Services.GetRequiredService<MessageStager>();
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);
        await stager.StageAsync(transaction, new ShipmentBooked(order, carrier), null, Ct);
        await transaction.CommitAsync(Ct);
    }
}
