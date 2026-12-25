using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>
/// What two hosts of one service share: the database (store), the broker (transport), the clock and the meters. Each host is a
/// separate <see cref="IHost"/> with its own relay, consumers and caches, as two processes would be.
/// </summary>
internal sealed class SharedInfrastructure : IAsyncDisposable
{
    public SharedInfrastructure()
    {
        Time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));
        Store = new InMemoryMessageStore(Time);
        Broker = new InMemoryTransport("memory", Time);
        Meters = new TestMeterFactory();
        Measure = new Measurements(Meters);
    }

    public FakeTimeProvider Time { get; }

    public InMemoryMessageStore Store { get; }

    public InMemoryTransport Broker { get; }

    public TestMeterFactory Meters { get; }

    public Measurements Measure { get; }

    public ShipmentProbe Probe { get; } = new();

    /// <summary>
    /// Waits for <paramref name="work"/> while moving the fake clock forward. The relay and the lease logic are timer driven, so
    /// something has to advance time, and it must not happen while the test is not waiting. The outcome is still decided by
    /// events (<paramref name="work"/> completes), never by how long the wait took; the 30-second guard only turns a hang into a failure.
    /// </summary>
    public async Task WithClockAsync(Task work, TimeSpan? step = null)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var ticker = new PeriodicTimer(TimeSpan.FromMilliseconds(2));
        var advance = step ?? TimeSpan.FromMilliseconds(100);
        while (!work.IsCompleted)
        {
            await ticker.WaitForNextTickAsync(guard.Token);
            Time.Advance(advance);
        }

        await work;
    }

    public async Task<T> WithClockAsync<T>(Task<T> work, TimeSpan? step = null)
    {
        await WithClockAsync((Task)work, step);
        return await work;
    }

    public async Task WithClockAsync(Func<bool> condition, TimeSpan? step = null)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var ticker = new PeriodicTimer(TimeSpan.FromMilliseconds(2));
        var advance = step ?? TimeSpan.FromMilliseconds(100);
        while (!condition())
        {
            await ticker.WaitForNextTickAsync(guard.Token);
            Time.Advance(advance);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Measure.Dispose();
        Meters.Dispose();
        await Broker.DisposeAsync();
    }
}

/// <summary>One service instance: <c>AddSinew()</c>, the generated module of the tests, messaging with a subscription, and the hosted services.</summary>
internal sealed class HostedApp : IAsyncDisposable
{
    private readonly IHost _host;

    private HostedApp(IHost host, SharedInfrastructure shared, IMessageStore store, ITransport transport)
    {
        _host = host;
        Shared = shared;
        Store = store;
        Transport = transport;
    }

    public SharedInfrastructure Shared { get; }

    public IMessageStore Store { get; }

    public ITransport Transport { get; }

    public IServiceProvider Services => _host.Services;

    public OutboxRelay Relay => Services.GetRequiredService<OutboxRelay>();

    public static HostedApp Create(
        SharedInfrastructure shared,
        Action<SinewMessagingBuilder>? configure = null,
        IMessageStore? store = null,
        ITransport? transport = null,
        Action<IServiceCollection>? services = null,
        bool subscribe = true,
        IMessageKeyProvider? shipmentKeys = null)
    {
        store ??= shared.Store;
        transport ??= shared.Broker;
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<TimeProvider>(shared.Time);
        builder.Services.AddSingleton<IMeterFactory>(shared.Meters);
        builder.Services.AddSingleton(shared.Probe);
        builder.Services.AddSinew().AddMessagingTestsModule();
        builder.Services.AddSinewMessaging(messaging =>
        {
            messaging.ServiceName = "shipping";
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.AddContract(HostingJsonContext.Default.ShipmentBooked, destination: "shipping", orderingKey: e => e.OrderId.ToString(), encrypt: shipmentKeys is not null);
            if (shipmentKeys is not null)
            {
                messaging.UseKeyProvider(shipmentKeys);
            }

            messaging.AddContract(HostingJsonContext.Default.CustomerNotified, destination: "notifications");
            messaging.AddContract(HostingJsonContext.Default.ShipmentLost, destination: "shipping");
            messaging.ConfigureRelay(relay =>
            {
                relay.LeaseTtl = TimeSpan.FromSeconds(10);
                relay.IdlePollInterval = TimeSpan.FromSeconds(1);
            });
            if (subscribe)
            {
                messaging.Subscribe("shipping", "shipping-consumer");
            }

            messaging.UseHost();
            configure?.Invoke(messaging);
        });

        // The last registration wins: every host sees the same database and broker, wrapped or not.
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(transport);
        services?.Invoke(builder.Services);
        return new HostedApp(builder.Build(), shared, store, transport);
    }

    public Task StartAsync(CancellationToken ct) => _host.StartAsync(ct);

    public Task StopAsync(CancellationToken ct) => _host.StopAsync(ct);

    /// <summary>Publishes in a scope with a system caller, in the scope's own transaction.</summary>
    public async Task PublishAsync<T>(T evt, CancellationToken ct)
        where T : IIntegrationEvent
    {
        await using var scope = Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));
        await scope.ServiceProvider.GetRequiredService<IDispatcher>().PublishAsync(evt, ct);
    }

    public async ValueTask DisposeAsync()
    {
        _host.Dispose();
        await ValueTask.CompletedTask;
    }
}
