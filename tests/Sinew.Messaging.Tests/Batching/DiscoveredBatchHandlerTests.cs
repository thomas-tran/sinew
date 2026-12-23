using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sinew.Messaging.Tests.Hosting;

namespace Sinew.Messaging.Tests.Batching;

[Message("depot.pallet-arrived", Version = 1)]
public sealed record PalletArrived(int Number) : IIntegrationEvent;

[Message("depot.pallet-weighed", Version = 1)]
public sealed record PalletWeighed(int Number) : IIntegrationEvent;

[Message("depot.pallet-lost", Version = 1)]
public sealed record PalletLost(int Number) : IIntegrationEvent;

[JsonSerializable(typeof(PalletArrived))]
[JsonSerializable(typeof(PalletWeighed))]
[JsonSerializable(typeof(PalletLost))]
internal sealed partial class DepotJsonContext : JsonSerializerContext
{
}

internal sealed class DepotProbe
{
    private readonly ConcurrentQueue<object> _handlers = new();

    /// <summary>The handler instance of each batch or event, in the order they ran.</summary>
    public object[] Handlers => [.. _handlers];

    public void Record(object handler) => _handlers.Enqueue(handler);
}

// Nothing in this project registers these handlers: the generated module does.
internal sealed class PalletArrivedBatchHandler(DepotProbe probe) : IBatchHandler<PalletArrived>
{
    public ValueTask HandleAsync(MessageBatch<PalletArrived> batch, CancellationToken ct)
    {
        probe.Record(this);
        return default;
    }
}

[HandlerLifetime(HandlerLifetime.Singleton)]
internal sealed class PalletWeights(DepotProbe probe) : IBatchHandler<PalletWeighed>, IEventHandler<PalletWeighed>
{
    public ValueTask HandleAsync(MessageBatch<PalletWeighed> batch, CancellationToken ct)
    {
        probe.Record(this);
        return default;
    }

    public ValueTask HandleAsync(PalletWeighed evt, CancellationToken ct)
    {
        probe.Record(this);
        return default;
    }
}

internal interface INeverRegistered;

internal sealed class PalletLostBatchHandler(INeverRegistered missing) : IBatchHandler<PalletLost>
{
    public INeverRegistered Missing { get; } = missing;

    public ValueTask HandleAsync(MessageBatch<PalletLost> batch, CancellationToken ct) => default;
}

/// <summary>The real generator output against the real host: which handler a batch subscription gets, and what an application that registers its own keeps.</summary>
public class DiscoveredBatchHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HostedApp App<T>(SharedInfrastructure shared, DepotProbe probe, Action<IServiceCollection>? services = null)
        where T : notnull =>
        HostedApp.Create(
            shared,
            messaging =>
            {
                messaging.AddContract(DepotJsonContext.Default.PalletArrived, destination: "depot");
                messaging.AddContract(DepotJsonContext.Default.PalletWeighed, destination: "depot");
                messaging.AddContract(DepotJsonContext.Default.PalletLost, destination: "depot");
                messaging.SubscribeBatch<T>("depot", "depot-batch", b => b.MaxSize = 1);
            },
            services: all =>
            {
                all.AddSingleton(probe);
                services?.Invoke(all);
            },
            subscribe: false);

    private static async Task PublishAndWaitAsync<T>(SharedInfrastructure shared, HostedApp app, DepotProbe probe, params T[] messages)
        where T : class, IIntegrationEvent
    {
        await app.StartAsync(Ct);
        foreach (var message in messages)
        {
            await app.PublishAsync(message, Ct);
        }

        await shared.WithClockAsync(() => probe.Handlers.Length == messages.Length);
        await app.StopAsync(Ct);
    }

    // The contract is a type parameter here, so the generator does not see a registration. That is how it looks when an
    // application registers a handler whose class is in another project.
    private static void RegisterElsewhere<T, THandler>(IServiceCollection services, ServiceLifetime lifetime = ServiceLifetime.Scoped)
        where T : notnull
        where THandler : class, IBatchHandler<T> =>
        services.Add(new ServiceDescriptor(typeof(IBatchHandler<T>), typeof(THandler), lifetime));

    [Fact]
    public async Task A_batch_handler_needs_no_registration_and_gets_an_instance_for_each_batch()
    {
        await using var shared = new SharedInfrastructure();
        var probe = new DepotProbe();
        await using var app = App<PalletArrived>(shared, probe);

        await PublishAndWaitAsync(shared, app, probe, new PalletArrived(1), new PalletArrived(2));

        Assert.All(probe.Handlers, h => Assert.IsType<PalletArrivedBatchHandler>(h));
        Assert.Equal(2, probe.Handlers.Distinct().Count());
    }

    [Fact]
    public async Task A_singleton_batch_handler_is_one_instance_for_every_batch_and_for_its_event_contract()
    {
        await using var shared = new SharedInfrastructure();
        var probe = new DepotProbe();
        await using var app = App<PalletWeighed>(shared, probe);

        await PublishAndWaitAsync(shared, app, probe, new PalletWeighed(1), new PalletWeighed(2));

        Assert.Same(app.Services.GetRequiredService<PalletWeights>(), Assert.Single(probe.Handlers.Distinct()));
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Singleton)]
    [InlineData(ServiceLifetime.Transient)]
    public async Task A_handler_the_application_registers_is_used_with_its_own_lifetime(ServiceLifetime lifetime)
    {
        await using var shared = new SharedInfrastructure();
        var probe = new DepotProbe();
        await using var app = App<PalletArrived>(shared, probe, services => RegisterElsewhere<PalletArrived, OwnHandler>(services, lifetime));

        await PublishAndWaitAsync(shared, app, probe, new PalletArrived(1), new PalletArrived(2));

        Assert.All(probe.Handlers, h => Assert.IsType<OwnHandler>(h));
        Assert.Equal(lifetime == ServiceLifetime.Singleton ? 1 : 2, probe.Handlers.Distinct().Count());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_module_does_not_change_what_the_application_resolves_in_either_order(bool moduleFirst)
    {
        var services = new ServiceCollection().AddSingleton(new DepotProbe());
        if (moduleFirst)
        {
            services.AddSinew().AddMessagingTestsModule();
        }

        services.TryAdd(new ServiceDescriptor(typeof(IBatchHandler<>).MakeGenericType(typeof(PalletArrived)), typeof(OwnHandler), ServiceLifetime.Transient));
        if (!moduleFirst)
        {
            services.AddSinew().AddMessagingTestsModule();
        }

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();

        Assert.IsType<OwnHandler>(Assert.Single(scope.ServiceProvider.GetServices<IBatchHandler<PalletArrived>>()));
        Assert.IsType<OwnHandler>(DiscoveredBatchHandlers.Find<PalletArrived>(scope.ServiceProvider));
    }

    [Fact]
    public async Task Handlers_of_two_modules_for_one_contract_stop_the_host_from_starting()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = App<PalletArrived>(shared, new DepotProbe(), RegisterAsAnotherModule<PalletArrived, OwnHandler>);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync(Ct));

        Assert.Contains("depot-batch", failure.Message, StringComparison.Ordinal);
        Assert.Contains("PalletArrived", failure.Message, StringComparison.Ordinal);
        Assert.Contains(typeof(PalletArrivedBatchHandler).FullName!, failure.Message, StringComparison.Ordinal);
        Assert.Contains(typeof(OwnHandler).FullName!, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_application_can_choose_between_the_handlers_of_two_modules()
    {
        await using var shared = new SharedInfrastructure();
        var probe = new DepotProbe();
        await using var app = App<PalletArrived>(shared, probe, services =>
        {
            RegisterAsAnotherModule<PalletArrived, OwnHandler>(services);
            RegisterElsewhere<PalletArrived, OwnHandler>(services);
        });

        await PublishAndWaitAsync(shared, app, probe, new PalletArrived(1));

        Assert.IsType<OwnHandler>(Assert.Single(probe.Handlers));
    }

    [Fact]
    public async Task Calling_the_module_twice_registers_a_handler_once()
    {
        await using var shared = new SharedInfrastructure();
        var probe = new DepotProbe();
        await using var app = App<PalletArrived>(shared, probe, services => services.AddMessagingTestsModule());

        await PublishAndWaitAsync(shared, app, probe, new PalletArrived(1));

        Assert.IsType<PalletArrivedBatchHandler>(Assert.Single(probe.Handlers));
    }

    [Fact]
    public async Task A_handler_whose_dependency_is_missing_fails_only_the_host_that_subscribes_it()
    {
        var module = new ServiceCollection().AddSinew().AddMessagingTestsModule();
        var batchHandlers = new ServiceCollection();
        foreach (var descriptor in module.Where(d => d.IsKeyedService))
        {
            ((IServiceCollection)batchHandlers).Add(descriptor);
        }

        await using var validated = batchHandlers.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        await using var shared = new SharedInfrastructure();
        await using var app = App<PalletLost>(shared, new DepotProbe());

        Assert.NotEmpty(batchHandlers);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync(Ct));
        Assert.Contains(nameof(INeverRegistered), failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_module_the_failure_says_how_the_handler_gets_registered()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = App<PalletArrived>(shared, new DepotProbe(), services => services.RemoveAllKeyed(typeof(IBatchHandler<>).MakeGenericType(typeof(PalletArrived)), "Sinew.BatchHandler"));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync(Ct));

        Assert.Contains("IBatchHandler<PalletArrived>", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Add{Module}Module()", failure.Message, StringComparison.Ordinal);
    }

    private static void RegisterAsAnotherModule<T, THandler>(IServiceCollection services)
        where T : notnull
        where THandler : class, IBatchHandler<T> =>
        services.TryAddEnumerable(ServiceDescriptor.KeyedScoped<IBatchHandler<T>, THandler>("Sinew.BatchHandler", static (provider, _) => ActivatorUtilities.CreateInstance<THandler>(provider)));

    // Private, so the generator leaves it to the tests that register it.
    private sealed class OwnHandler(DepotProbe probe) : IBatchHandler<PalletArrived>
    {
        public ValueTask HandleAsync(MessageBatch<PalletArrived> batch, CancellationToken ct)
        {
            probe.Record(this);
            return default;
        }
    }
}
