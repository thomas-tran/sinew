using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging.Tests.Hosting;

namespace Sinew.Messaging.Tests.Batching;

/// <summary>What a batch handler saw of one batch.</summary>
internal sealed record SeenBatch(string[] Carriers, CallerKind CallerKind, string? Tenant, bool HasTransaction);

internal sealed class BatchProbe
{
    private readonly Channel<SeenBatch> _batches = Channel.CreateUnbounded<SeenBatch>();
    private readonly ConcurrentQueue<SeenBatch> _all = new();

    public IReadOnlyList<SeenBatch> All => _all.ToArray();

    public Func<MessageBatch<ShipmentBooked>, CancellationToken, ValueTask>? Script { get; set; }

    public void Record(SeenBatch batch)
    {
        _all.Enqueue(batch);
        _batches.Writer.TryWrite(batch);
    }

    public async Task<SeenBatch> NextAsync(CancellationToken ct)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(ct);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        return await _batches.Reader.ReadAsync(guard.Token);
    }
}

internal sealed class ShipmentBatchHandler(BatchProbe probe, ICallerContext caller) : IBatchHandler<ShipmentBooked>
{
    public async ValueTask HandleAsync(MessageBatch<ShipmentBooked> batch, CancellationToken ct)
    {
        probe.Record(new SeenBatch(batch.Select(i => i.Message.Carrier).ToArray(), caller.Kind, caller.Tenant, batch.HasTransaction));
        if (probe.Script is { } script)
        {
            await script(batch, ct);
        }
    }
}

/// <summary>Batch subscriptions end to end: the outbox relay, the in-memory transport, the batching sink, the consumer and a DI-resolved handler.</summary>
public class BatchSubscriptionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HostedApp App(SharedInfrastructure shared, BatchProbe probe, Action<BatchOptions>? batch = null, Action<SinewMessagingBuilder>? more = null, ITransport? transport = null, bool register = true) =>
        HostedApp.Create(
            shared,
            messaging =>
            {
                messaging.SubscribeBatch<ShipmentBooked>("shipping", "shipping-batch", batch);
                more?.Invoke(messaging);
            },
            transport: transport,
            services: services =>
            {
                services.AddSingleton(probe);
                if (register)
                {
                    services.AddScoped<IBatchHandler<ShipmentBooked>, ShipmentBatchHandler>();
                }
            },
            subscribe: false);

    private static async Task StageAsync(HostedApp app, string carrier, string? tenant = null)
    {
        var stager = app.Services.GetRequiredService<MessageStager>();
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);
        await stager.StageAsync(transaction, new ShipmentBooked(Guid.NewGuid(), carrier), tenant is null ? null : new StageOptions { Tenant = tenant }, Ct);
        await transaction.CommitAsync(Ct);
    }

    [Fact]
    public async Task Published_events_reach_the_batch_handler_as_one_batch_in_one_transaction_as_a_workload_caller()
    {
        await using var shared = new SharedInfrastructure();
        var probe = new BatchProbe();
        await using var app = App(shared, probe, b => b.MaxSize = 3);
        await app.StartAsync(Ct);

        foreach (var carrier in new[] { "a", "b", "c" })
        {
            await StageAsync(app, carrier);
        }

        var batch = await shared.WithClockAsync(probe.NextAsync(Ct));
        await app.StopAsync(Ct);

        Assert.Equal(["a", "b", "c"], batch.Carriers);
        Assert.Equal(CallerKind.Workload, batch.CallerKind);
        Assert.True(batch.HasTransaction);
    }

    [Fact]
    public async Task A_batch_that_does_not_fill_is_handed_over_when_the_wait_runs_out()
    {
        await using var shared = new SharedInfrastructure();
        var probe = new BatchProbe();
        await using var app = App(shared, probe, b =>
        {
            b.MaxSize = 10;
            b.MaxWait = TimeSpan.FromSeconds(3);
        });
        await app.StartAsync(Ct);

        await StageAsync(app, "a");
        await StageAsync(app, "b");
        var batch = await shared.WithClockAsync(probe.NextAsync(Ct));
        await app.StopAsync(Ct);

        Assert.Equal(["a", "b"], batch.Carriers);
    }

    [Fact]
    public async Task A_batch_handler_runs_as_the_tenant_of_its_messages_and_tenants_are_not_mixed()
    {
        await using var shared = new SharedInfrastructure();
        var probe = new BatchProbe();

        // The receiver holds MaxSize times MaxConcurrentBatches messages, shared by every tenant's open batch. With 2 times 1 the two
        // tenants' first messages would take every slot and neither batch could fill; the room for a second batch is what lets t1 close by size.
        // MaxWait is far longer than the test advances the clock on its own, so tenant-1 can only close by size. With a short wait the
        // clock ticks, which run on real time and not on delivery, could expire the tenant-2 batch before tenant-1's second message arrived.
        await using var app = App(shared, probe, b =>
        {
            b.MaxSize = 2;
            b.MaxConcurrentBatches = 2;
            b.MaxWait = TimeSpan.FromHours(1);
        });
        await app.StartAsync(Ct);

        await StageAsync(app, "t1-a", "tenant-1");
        await StageAsync(app, "t2-a", "tenant-2");
        await StageAsync(app, "t1-b", "tenant-1");
        var first = await shared.WithClockAsync(probe.NextAsync(Ct));
        shared.Time.Advance(TimeSpan.FromHours(1));
        var second = await probe.NextAsync(Ct);
        await app.StopAsync(Ct);

        Assert.Equal(["t1-a", "t1-b"], first.Carriers);
        Assert.Equal("tenant-1", first.Tenant);
        Assert.Equal(["t2-a"], second.Carriers);
        Assert.Equal("tenant-2", second.Tenant);
    }

    [Fact]
    public async Task A_contract_without_a_batch_handler_on_the_same_destination_is_rejected_and_the_batch_is_unaffected()
    {
        await using var shared = new SharedInfrastructure();
        var probe = new BatchProbe();
        await using var app = App(shared, probe, b => b.MaxSize = 1);
        await app.StartAsync(Ct);
        var stager = app.Services.GetRequiredService<MessageStager>();
        await using (var transaction = await app.Store.BeginTransactionAsync(Ct))
        {
            await stager.StageAsync(transaction, new ShipmentLost(Guid.NewGuid()), null, Ct);
            await transaction.CommitAsync(Ct);
        }

        await StageAsync(app, "ok");
        var batch = await shared.WithClockAsync(probe.NextAsync(Ct));
        await shared.WithClockAsync(() => shared.Broker.Rejected.Count == 1);
        await app.StopAsync(Ct);

        Assert.Equal(["ok"], batch.Carriers);
        Assert.Equal(RejectReason.NoHandler, Assert.Single(shared.Broker.Rejected).Reason);
    }

    [Fact]
    public async Task A_batch_subscription_without_a_registered_handler_fails_when_the_host_starts()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = App(shared, new BatchProbe(), register: false);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync(Ct));

        Assert.Contains("IBatchHandler<ShipmentBooked>", failure.Message);
        Assert.Contains("shipping-batch", failure.Message);
    }

    [Fact]
    public async Task MaxInFlight_does_not_apply_to_a_batch_subscription_and_setting_it_is_refused()
    {
        await using var shared = new SharedInfrastructure();
        var failure = Assert.Throws<InvalidOperationException>(() => HostedApp.Create(
            shared,
            messaging => messaging.SubscribeBatch<ShipmentBooked>("shipping", "shipping-batch", configure: o => o.MaxInFlight = 8),
            subscribe: false));

        Assert.Contains("MaxInFlight", failure.Message);
        Assert.Contains("shipping-batch", failure.Message);
    }

    [Fact]
    public async Task A_contract_that_is_not_registered_for_the_destination_is_refused_when_messaging_is_added()
    {
        await using var shared = new SharedInfrastructure();
        var failure = Assert.Throws<InvalidOperationException>(() => HostedApp.Create(
            shared,
            messaging => messaging.SubscribeBatch<CustomerNotified>("shipping", "wrong-destination"),
            subscribe: false));

        Assert.Contains("CustomerNotified", failure.Message);
        Assert.Contains("shipping", failure.Message);
    }

    [Fact]
    public async Task A_transport_that_cannot_hold_the_batch_fails_the_host_start_naming_both_numbers()
    {
        await using var shared = new SharedInfrastructure();
        var limited = new CapabilityOverride(shared.Broker, shared.Broker.Capabilities with { MaxBatchSize = 5 });
        await using var app = App(shared, new BatchProbe(), b => b.MaxSize = 6, transport: limited);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync(Ct));

        Assert.Contains("6", failure.Message);
        Assert.Contains("5", failure.Message);
        Assert.Contains("shipping-batch", failure.Message);
    }

    [Fact]
    public async Task A_transport_whose_limit_is_met_starts_normally()
    {
        await using var shared = new SharedInfrastructure();
        var limited = new CapabilityOverride(shared.Broker, shared.Broker.Capabilities with { MaxBatchSize = 6 });
        await using var app = App(shared, new BatchProbe(), b => b.MaxSize = 6, transport: limited);

        await app.StartAsync(Ct);
        await app.StopAsync(Ct);
    }

    [Fact]
    public async Task A_failing_message_is_retried_alone_and_its_neighbours_commit()
    {
        await using var shared = new SharedInfrastructure();
        var probe = new BatchProbe
        {
            Script = (batch, _) => batch.Any(i => i.Message.Carrier == "poison") ? throw new InvalidOperationException("poison") : default,
        };
        await using var app = App(shared, probe, b => b.MaxSize = 3);
        await app.StartAsync(Ct);

        foreach (var carrier in new[] { "a", "poison", "c" })
        {
            await StageAsync(app, carrier);
        }

        // The first run holds all three; the isolation then runs each alone.
        await shared.WithClockAsync(() => shared.Measure.Sum("sinew.consumer.handled", "sinew.outcome", "success") == 2
            && shared.Measure.Sum("sinew.consumer.handled", "sinew.outcome", "retry") >= 1);
        await app.StopAsync(Ct);

        Assert.Equal([3], probe.All.Take(1).Select(b => b.Carriers.Length));
        Assert.Equal(1, shared.Measure.Sum("sinew.batch.isolations"));
    }

    private sealed class CapabilityOverride(ITransport inner, TransportCapabilities capabilities) : ITransport
    {
        public string Name => inner.Name;

        public TransportCapabilities Capabilities => capabilities;

        public ValueTask<ITransportSender> CreateSenderAsync(SenderDescriptor route, CancellationToken ct) => inner.CreateSenderAsync(route, ct);

        public ValueTask<IReceiver> CreateReceiverAsync(SubscriptionDescriptor subscription, IMessageSink sink, CancellationToken ct) =>
            inner.CreateReceiverAsync(subscription, sink, ct);

        public ValueTask DisposeAsync() => default;
    }
}
