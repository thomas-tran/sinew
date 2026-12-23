using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.Testing.Tests;

[Message("orders.order-shipped", Version = 1)]
public sealed record OrderShipped(Guid OrderId) : IIntegrationEvent;

[JsonSerializable(typeof(OrderShipped))]
internal sealed partial class ShippingJsonContext : JsonSerializerContext;

/// <summary>What one service did with the events it consumed.</summary>
public sealed class ShippedOrders
{
    public ConcurrentQueue<Guid> Ids { get; } = new();
}

public sealed class OrderShippedHandler(ShippedOrders orders, IDispatcher dispatcher) : IEventHandler<OrderShipped>
{
    public async ValueTask HandleAsync(OrderShipped evt, CancellationToken ct)
    {
        await dispatcher.SendAsync(new ReserveStock(evt.OrderId), ct);
        orders.Ids.Enqueue(evt.OrderId);
    }
}

public class TestHostMessagingTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    #region test-messaging-host
    private static ValueTask<TestHost> StartServiceAsync(InMemoryTransport broker, bool consumes) =>
        TestHost.StartAsync(
            s => s.AddTestsModule(),
            services: s => s
                .AddSingleton<ShippedOrders>()
                .AddSinewMessaging(messaging =>
                {
                    messaging.ServiceName = consumes ? "warehouse" : "shop";
                    messaging.UseInMemoryStore();
                    messaging.UseSharedInMemoryTransport(broker);
                    messaging.AddContract(ShippingJsonContext.Default.OrderShipped, destination: "orders");
                    messaging.ConfigureRelay(relay => relay.IdlePollInterval = TimeSpan.FromMilliseconds(20));
                    if (consumes)
                    {
                        messaging.Subscribe("orders", "warehouse");
                    }

                    messaging.UseHost();
                }));
    #endregion test-messaging-host

    #region test-messaging-flow
    [Fact]
    public async Task An_event_published_by_one_service_is_consumed_by_another_on_the_same_broker()
    {
        await using var broker = new InMemoryTransport("memory", TimeProvider.System);
        await using var shop = await StartServiceAsync(broker, consumes: false);
        await using var warehouse = await StartServiceAsync(broker, consumes: true);
        await shop.StartHostedServicesAsync(Ct);
        await warehouse.StartHostedServicesAsync(Ct);
        var order = Guid.NewGuid();

        await shop.PublishAsync(new OrderShipped(order), ct: Ct);
        var settled = await broker.WaitForSettlementAsync(m => m.Source == "orders", Timeout, Ct);

        Assert.Equal(SettlementKind.Complete, settled.Kind);
        Assert.Equal([order], warehouse.Services.GetRequiredService<ShippedOrders>().Ids);
        Assert.Equal(order, Assert.Single(warehouse.Messages.SentOf<ReserveStock>()).OrderId);
        Assert.Empty(shop.Services.GetRequiredService<ShippedOrders>().Ids);
    }
    #endregion test-messaging-flow

    [Fact]
    public async Task Hosted_services_do_not_run_until_the_test_starts_them()
    {
        var calls = new ConcurrentQueue<string>();
        await using var host = await StartWithAsync(new SpyService("a", calls));

        Assert.Empty(calls);
        await host.StartHostedServicesAsync(Ct);
        Assert.Equal(["a start"], calls);
    }

    [Fact]
    public async Task Dispose_stops_the_started_services_in_reverse_order_before_the_provider_is_gone()
    {
        var calls = new ConcurrentQueue<string>();
        var host = await StartWithAsync(new SpyService("a", calls), new SpyService("b", calls));
        await host.StartHostedServicesAsync(Ct);

        await host.DisposeAsync();
        await host.DisposeAsync();

        Assert.Equal(["a start", "b start", "b stop", "a stop"], calls);
    }

    [Fact]
    public async Task A_service_that_fails_to_start_fails_the_test_and_the_earlier_ones_are_still_stopped()
    {
        var calls = new ConcurrentQueue<string>();
        var host = await StartWithAsync(new SpyService("a", calls), new SpyService("b", calls) { FailsToStart = true }, new SpyService("c", calls));

        await Assert.ThrowsAsync<InvalidTimeZoneException>(() => host.StartHostedServicesAsync(Ct));
        await host.DisposeAsync();

        Assert.Equal(["a start", "b start", "a stop"], calls);
    }

    [Fact]
    public async Task A_service_that_fails_to_stop_does_not_keep_the_others_running()
    {
        var calls = new ConcurrentQueue<string>();
        var host = await StartWithAsync(new SpyService("a", calls), new SpyService("b", calls) { FailsToStop = true });
        await host.StartHostedServicesAsync(Ct);

        await Assert.ThrowsAsync<InvalidTimeZoneException>(async () => await host.DisposeAsync());

        Assert.Equal(["a start", "b start", "b stop", "a stop"], calls);
        Assert.Throws<ObjectDisposedException>(() => host.Services.GetService<MessageLog>());
    }

    [Fact]
    public async Task Hosted_services_start_once()
    {
        await using var host = await StartWithAsync();
        await host.StartHostedServicesAsync(Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartHostedServicesAsync(Ct));
    }

    [Fact]
    public async Task Lifecycle_services_get_every_phase_of_the_application_host()
    {
        var calls = new ConcurrentQueue<string>();
        var host = await StartWithAsync(new LifecycleSpy(calls), new SpyService("b", calls));

        await host.StartHostedServicesAsync(Ct);
        await host.DisposeAsync();

        Assert.Equal(["starting", "start", "b start", "started", "stopping", "b stop", "stop", "stopped"], calls);
    }

    private static ValueTask<TestHost> StartWithAsync(params IHostedService[] hosted) =>
        TestHost.StartAsync(s => s.AddTestsModule(), services: s => hosted.ToList().ForEach(service => s.AddSingleton(service)));

    private sealed class SpyService(string name, ConcurrentQueue<string> calls) : IHostedService
    {
        public bool FailsToStart { get; init; }

        public bool FailsToStop { get; init; }

        public Task StartAsync(CancellationToken cancellationToken) => Record("start", FailsToStart);

        public Task StopAsync(CancellationToken cancellationToken) => Record("stop", FailsToStop);

        private Task Record(string phase, bool fails)
        {
            calls.Enqueue($"{name} {phase}");
            return fails ? Task.FromException(new InvalidTimeZoneException()) : Task.CompletedTask;
        }
    }

    private sealed class LifecycleSpy(ConcurrentQueue<string> calls) : IHostedLifecycleService
    {
        public Task StartingAsync(CancellationToken cancellationToken) => Record("starting");

        public Task StartAsync(CancellationToken cancellationToken) => Record("start");

        public Task StartedAsync(CancellationToken cancellationToken) => Record("started");

        public Task StoppingAsync(CancellationToken cancellationToken) => Record("stopping");

        public Task StopAsync(CancellationToken cancellationToken) => Record("stop");

        public Task StoppedAsync(CancellationToken cancellationToken) => Record("stopped");

        private Task Record(string phase)
        {
            calls.Enqueue(phase);
            return Task.CompletedTask;
        }
    }
}
