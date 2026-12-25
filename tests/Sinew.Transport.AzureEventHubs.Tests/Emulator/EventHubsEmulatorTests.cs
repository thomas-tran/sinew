using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Azure.Storage.Blobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew.Messaging;

namespace Sinew.Transport.AzureEventHubs.Tests.Emulator;

/// <summary>What only the real client library shows: checkpoints in a container, partitions that move between instances, and its errors.</summary>
[Trait("Category", "Integration")]
public sealed class EventHubsEmulatorTests(EventHubsEmulatorFixture emulator) : IAsyncLifetime
{
    private const string Hub = EventHubsEmulatorFixture.BehaviourHub;
    private const string Group = EventHubsEmulatorFixture.BehaviourGroup;

    private readonly List<IAsyncDisposable> _resources = [];
    private readonly ScopedMeterFactory _meters = new();
    private readonly RecordingLogger _log = new();
    private BlobContainerClient _checkpoints = null!;

    public async ValueTask InitializeAsync()
    {
        emulator.SkipUnlessAvailable();
        _checkpoints = await emulator.CheckpointsAtTheEndAsync(Hub, Group);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var resource in Enumerable.Reverse(_resources))
        {
            await resource.DisposeAsync();
        }

        _meters.Dispose();
    }

    [Fact]
    public async Task A_new_instance_continues_after_the_saved_checkpoint()
    {
        var first = Transport();
        var before = await ListenAsync(first);
        await SendAsync(first, "a", "b", "c");
        await before.NextIdsAsync(3);
        await EventHubsHarness.UntilAsync(() => before.Active == 0);
        await before.Receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(10)), CancellationToken.None);

        var second = Transport();
        var after = await ListenAsync(second);
        await SendAsync(second, "d");

        Assert.Equal("d", (await after.NextAsync()).NativeMessageId);
        Assert.Equal(["a", "b", "c"], before.Ids);
    }

    [Fact]
    public async Task A_second_instance_takes_partitions_over_and_running_handlers_of_the_first_are_cancelled()
    {
        using var lost = _meters.Probe("sinew.consumer.lease.lost");
        var first = Transport();
        var blocked = await ListenAsync(
            first,
            async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return SettlementDecision.Complete;
            },
            maxInFlight: 100);
        var ids = Enumerable.Range(0, 40).Select(i => "m" + i).ToArray();
        foreach (var id in ids)
        {
            await SendAsync(first, [id], key: id);
        }

        await blocked.NextIdsAsync(ids.Length);

        var taking = await ListenAsync(Transport(), maxInFlight: 100);
        await EventHubsHarness.UntilAsync(() => lost.Total >= 2);
        await EventHubsHarness.UntilAsync(() => blocked.Active + taking.Ids.Distinct().Count() >= ids.Length);

        Assert.NotEmpty(taking.Ids);
        Assert.InRange(blocked.Active, 1, ids.Length - 1);
        Assert.Contains(_log.Entries, e => e.Id == 601);
    }

    [Fact]
    public async Task Delivery_goes_on_soon_after_the_connections_are_lost()
    {
        await using var proxy = new CuttableProxy(emulator.ConnectionString);
        var direct = Transport();
        var listener = await ListenAsync(Transport(connectionString: proxy.ConnectionString));
        await SendAsync(direct, "before");
        Assert.Equal("before", (await listener.NextAsync()).NativeMessageId);

        Assert.NotEqual(0, proxy.Cut());
        await SendAsync(direct, "after");

        await EventHubsHarness.UntilAsync(() => listener.Ids.Contains("after"));
    }

    [Fact]
    public async Task An_event_without_a_binary_body_does_not_stop_its_partition()
    {
        var transport = Transport();
        var listener = await ListenAsync(transport);
        await using var foreign = new EventHubProducerClient(emulator.ConnectionString, Hub);
        await foreign.SendAsync([EventHubsHarness.ValueBody("bad")], new SendEventOptions { PartitionKey = "k" }, TestContext.Current.CancellationToken);

        await SendAsync(transport, "good");

        Assert.Equal("good", (await listener.NextAsync()).NativeMessageId);
        Assert.Contains(_log.Entries, e => e.Id == 605);
    }

    [Fact]
    public async Task Native_properties_and_the_position_arrive()
    {
        var transport = Transport();
        var listener = await ListenAsync(transport);
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = Hub, Destination = Hub }, CancellationToken.None);

        await sender.SendBatchAsync(new[] { EventHubsHarness.Envelope("a", orderingKey: "k", subject: "orders.au", correlationId: "c-1") }, CancellationToken.None);
        var envelope = await listener.NextAsync();

        Assert.Equal(("a", "c-1", "orders.au", "application/json"), (envelope.NativeMessageId, envelope.NativeCorrelationId, envelope.NativeSubject, envelope.NativeContentType));
        Assert.NotNull(envelope.Partition);
        Assert.NotNull(envelope.Offset);
        Assert.NotNull(envelope.EnqueuedAt);
    }

    [Fact]
    public async Task The_backlog_is_read_from_the_partition()
    {
        var transport = Transport(o => o.MaxUnsettledEvents = 2);
        var listener = await ListenAsync(transport, (_, _) => new(SettlementDecision.Deferred));
        await SendAsync(transport, "a", "b", "c", "d", "e");
        await listener.NextAsync();

        Assert.Equal(4, await ((IBacklogReportingReceiver)listener.Receiver).GetBacklogAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_missing_event_hub_and_a_missing_consumer_group_are_named_at_startup()
    {
        var hub = await Assert.ThrowsAsync<EventHubsTopologyException>(async () => await Transport(o => o.Hub("invoices")).CheckTopologyAsync(CancellationToken.None));
        await using var receiver = await Transport().CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "shipping", Source = Hub }, new Listener(null), CancellationToken.None);
        var group = await Assert.ThrowsAsync<EventHubsTopologyException>(async () => await receiver.StartAsync(CancellationToken.None));

        Assert.Equal("invoices", hub.EntityName);
        Assert.Equal(Hub + "/shipping", group.EntityName);
    }

    [Fact]
    public async Task A_consumer_group_that_another_instance_reads_passes_the_startup_check()
    {
        var running = Transport();
        var listener = await ListenAsync(running);
        await SendAsync(running, "a");
        await listener.NextAsync();

        await Transport(o => o.ConsumerGroup(Hub, Group)).CheckTopologyAsync(CancellationToken.None);

        await EventHubsHarness.UntilAsync(() => _checkpoints.GetBlobs().Any(b => b.Name.Contains("/checkpoint/", StringComparison.Ordinal)));
        await SendAsync(running, "b");
        Assert.Equal("b", (await listener.NextAsync()).NativeMessageId);
        Assert.False(((IFaultReportingReceiver)listener.Receiver).Faulted.IsCompleted);
    }

    [Fact]
    public async Task A_checkpoint_container_deleted_while_running_is_reported_as_a_fault()
    {
        var transport = Transport();
        var listener = await ListenAsync(transport);
        await SendAsync(transport, "a");
        await listener.NextAsync();

        await _checkpoints.DeleteAsync(cancellationToken: TestContext.Current.CancellationToken);

        var fault = await ((IFaultReportingReceiver)listener.Receiver).Faulted.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.NotNull(fault.InnerException);
    }

    [Fact]
    public async Task The_emulator_registration_creates_its_container_checks_the_topology_and_delivers()
    {
        var container = "reg-" + Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddSinewMessaging(b => b.UseInMemoryStore().UseAzureEventHubsEmulator(
            emulator.ConnectionString, emulator.StorageConnectionString, o =>
            {
                o.Hub("shop", Hub).ConsumerGroup("shop", "accounting", Group);
                o.StartFrom = EventHubsStartPosition.Earliest;
            },
            checkpointContainer: container));
        await using var provider = services.BuildServiceProvider();
        foreach (var check in provider.GetServices<IHostedService>().OfType<EventHubsTopologyCheck>())
        {
            await check.StartAsync(CancellationToken.None);
        }

        var transport = provider.GetRequiredService<AzureEventHubsTransport>();
        var id = Guid.NewGuid().ToString("N");
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "shop", Destination = "shop" }, CancellationToken.None);
        await sender.SendBatchAsync(new[] { EventHubsHarness.Envelope(id) }, CancellationToken.None);
        var listener = new Listener(null);
        await using var receiver = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "accounting", Source = "shop", MaxInFlight = 10 }, listener, CancellationToken.None);
        await receiver.StartAsync(CancellationToken.None);

        await EventHubsHarness.UntilAsync(() => listener.Ids.Contains(id));
        Assert.True(await new BlobContainerClient(emulator.StorageConnectionString, container).ExistsAsync(TestContext.Current.CancellationToken));
    }

    private AzureEventHubsTransport Transport(Action<AzureEventHubsOptions>? configure = null, string? connectionString = null)
    {
        var options = new AzureEventHubsOptions
        {
            CheckpointInterval = TimeSpan.FromMilliseconds(500),
            LoadBalancingInterval = TimeSpan.FromSeconds(1),
            PartitionOwnershipExpiration = TimeSpan.FromSeconds(10),
        };
        configure?.Invoke(options);
        var connector = new EventHubsConnector(new EventHubsAddress(null, null, connectionString ?? emulator.ConnectionString), _checkpoints, options);
        var transport = new AzureEventHubsTransport("emulator", connector, options, meterFactory: _meters, logger: _log);
        _resources.Add(transport);
        return transport;
    }

    private async Task<Listener> ListenAsync(
        AzureEventHubsTransport transport, Func<IncomingEnvelope, CancellationToken, ValueTask<SettlementDecision>>? decide = null, int maxInFlight = 1)
    {
        var listener = new Listener(decide);
        var receiver = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = Group, Source = Hub, MaxInFlight = maxInFlight }, listener, CancellationToken.None);
        _resources.Add(receiver);
        listener.Receiver = receiver;
        await receiver.StartAsync(CancellationToken.None);
        return listener;
    }

    private static Task SendAsync(AzureEventHubsTransport transport, params string[] ids) => SendAsync(transport, ids, "k");

    private static async Task SendAsync(AzureEventHubsTransport transport, string[] ids, string key)
    {
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = Hub, Destination = Hub }, CancellationToken.None);
        await sender.SendBatchAsync(ids.Select(id => EventHubsHarness.Envelope(id, orderingKey: key)).ToArray(), CancellationToken.None);
    }
}
