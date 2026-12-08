using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging.Tests.Hosting;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Ordering;

/// <summary>Ordered subscriptions end to end: relay, in-memory transport, ordering sink, consumer and a generated event handler.</summary>
public class OrderedSubscriptionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HostedApp App(SharedInfrastructure shared, Action<SubscriptionOptions>? configure = null, ITransport? transport = null) =>
        HostedApp.Create(
            shared,
            messaging => messaging.Subscribe("shipping", "shipping-ordered", options =>
            {
                options.OrderedByKey = true;
                options.MaxInFlight = 4;
                configure?.Invoke(options);
            }),
            transport: transport,
            subscribe: false);

    private static async Task StageAsync(HostedApp app, Guid order, string carrier)
    {
        var stager = app.Services.GetRequiredService<MessageStager>();
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);
        await stager.StageAsync(transaction, new ShipmentBooked(order, carrier), null, Ct);
        await transaction.CommitAsync(Ct);
    }

    [Fact]
    public async Task A_failing_message_is_retried_in_place_and_the_messages_behind_it_wait()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = App(shared);
        var handled = new ConcurrentQueue<string>();
        var failures = 0;
        shared.Probe.Script = (evt, _, _) =>
        {
            handled.Enqueue(evt.Carrier);
            return evt.Carrier == "a" && Interlocked.Increment(ref failures) <= 2 ? throw new InvalidOperationException("transient") : default;
        };
        await app.StartAsync(Ct);
        var order = Guid.NewGuid();

        foreach (var carrier in new[] { "a", "b", "c" })
        {
            await StageAsync(app, order, carrier);
        }

        await shared.WithClockAsync(() => shared.Broker.Settlements.Count(s => s.Kind == SettlementKind.Complete) == 3);
        await app.StopAsync(Ct);

        Assert.Equal(["a", "a", "a", "b", "c"], handled.ToArray());

        // The retries never went back to the broker, which is where a later message could have overtaken them.
        Assert.DoesNotContain(shared.Broker.Settlements, s => s.Kind == SettlementKind.RetryLater);
        Assert.Equal(2, shared.Measure.Sum("sinew.ordered.retries"));
    }

    [Fact]
    public async Task Different_keys_are_handled_at_the_same_time()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = App(shared);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        shared.Probe.Script = async (evt, _, _) =>
        {
            if (evt.Carrier == "slow")
            {
                await release.Task;
            }
        };
        await app.StartAsync(Ct);

        await StageAsync(app, Guid.NewGuid(), "slow");
        await StageAsync(app, Guid.NewGuid(), "fast");
        await shared.WithClockAsync(() => shared.Probe.Completed.Count == 1);
        var completedBeforeRelease = shared.Probe.Completed.Count;
        release.SetResult();
        await shared.WithClockAsync(() => shared.Probe.Completed.Count == 2);
        await app.StopAsync(Ct);

        Assert.Equal(1, completedBeforeRelease);
    }

    [Fact]
    public async Task A_transport_that_cannot_order_fails_the_host_start()
    {
        await using var shared = new SharedInfrastructure();
        var unordered = new CapabilityOverride(shared.Broker, shared.Broker.Capabilities with { Ordering = OrderingModel.None });
        await using var app = App(shared, transport: unordered);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync(Ct));

        Assert.Contains("shipping-ordered", failure.Message);
        Assert.Contains("OrderingModel.None", failure.Message);
    }

    [Fact]
    public async Task An_ordered_subscription_cannot_also_collect_batches()
    {
        await using var shared = new SharedInfrastructure();

        var failure = Assert.Throws<InvalidOperationException>(() => HostedApp.Create(
            shared,
            messaging => messaging.SubscribeBatch<ShipmentBooked>("shipping", "shipping-batch", configure: o => o.OrderedByKey = true),
            subscribe: false));

        Assert.Contains("OrderedByKey", failure.Message);
        Assert.Contains("shipping-batch", failure.Message);
    }

    [Fact]
    public async Task An_ordered_subscription_cannot_leave_failures_to_the_broker()
    {
        await using var shared = new SharedInfrastructure();

        var failure = Assert.Throws<InvalidOperationException>(() => App(shared, o => o.FailurePolicy = FailurePolicies.BrokerManaged));

        Assert.Contains("BrokerManaged", failure.Message);
        Assert.Contains("shipping-ordered", failure.Message);
    }

    [Fact]
    public async Task The_in_memory_transport_gives_an_ordered_queue_to_one_receiver()
    {
        await using var shared = new SharedInfrastructure();
        var ordered = new SubscriptionDescriptor { Subscription = "a", Source = "q", Ordered = true };
        var sink = new CollectingSink();
        var first = await shared.Broker.CreateReceiverAsync(ordered, sink, Ct);
        await first.StartAsync(Ct);

        var second = await shared.Broker.CreateReceiverAsync(ordered with { Subscription = "b" }, sink, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await second.StartAsync(Ct));
        var competing = await shared.Broker.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "c", Source = "q" }, sink, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await competing.StartAsync(Ct));

        // Once the ordered receiver has stopped, the queue is free again.
        await first.StopAsync(new DrainOptions(TimeSpan.Zero), Ct);
        await second.DisposeAsync();
        var third = await shared.Broker.CreateReceiverAsync(ordered with { Subscription = "d" }, sink, Ct);
        await third.StartAsync(Ct);
        await third.DisposeAsync();
        await first.DisposeAsync();
        await competing.DisposeAsync();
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
