using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Publishing;

/// <summary>
/// The real container: <c>AddSinew()</c>, the messaging builder, the in-memory store and transport, a fake clock and one scope with a caller.
/// The store and transport are wrapped so a test can inject the crashes between commit and send.
/// </summary>
internal sealed class OutboxApp : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;
    private readonly List<IAsyncDisposable> _receivers = [];

    private OutboxApp(ServiceProvider provider, FakeTimeProvider time, InMemoryMessageStore inner, CrashingStore store, FaultyTransport transport, InMemoryTransport broker, TestMeterFactory meters)
    {
        _provider = provider;
        Time = time;
        InnerStore = inner;
        Store = store;
        Transport = transport;
        Broker = broker;
        Meters = meters;
        Measure = new Measurements(meters);
        _scope = provider.CreateAsyncScope();
        _scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));
    }

    public FakeTimeProvider Time { get; }

    public InMemoryMessageStore InnerStore { get; }

    public CrashingStore Store { get; }

    public IServiceProvider Provider => _provider;

    public FaultyTransport Transport { get; }

    public InMemoryTransport Broker { get; }

    public TestMeterFactory Meters { get; }

    public Measurements Measure { get; }

    public IServiceProvider Services => _scope.ServiceProvider;

    public IDispatcher Dispatcher => Services.GetRequiredService<IDispatcher>();

    /// <summary>A second scope with its own caller, over the same store: another request, possibly of another tenant.</summary>
    public AsyncServiceScope NewScope(ICallerContext caller)
    {
        var scope = _provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(caller);
        return scope;
    }

    public IMessageScheduler Scheduler => Services.GetRequiredService<IMessageScheduler>();

    public StoreTransactionAccessor Transactions => Services.GetRequiredService<StoreTransactionAccessor>();

    public OutboxRelay Relay => _provider.GetRequiredService<OutboxRelay>();

    public MessageSerializer Serializer => _provider.GetRequiredService<MessageSerializer>();

    public MessageStager Stager => _provider.GetRequiredService<MessageStager>();

    /// <param name="store">An existing store to run over, as a restarted process does. Pass its clock as <paramref name="time"/> too.</param>
    public static OutboxApp Create(Action<SinewMessagingBuilder>? configure = null, Action<IServiceCollection>? services = null, InMemoryMessageStore? store = null, FakeTimeProvider? time = null)
    {
        time ??= new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));
        var meters = new TestMeterFactory();
        var inner = store ?? new InMemoryMessageStore(time);
        var broker = new InMemoryTransport("memory", time);
        var crashing = new CrashingStore(inner);
        var transport = new FaultyTransport(broker);

        var collection = new ServiceCollection();
        collection.AddSingleton<TimeProvider>(time);
        collection.AddSingleton<IMeterFactory>(meters);
        collection.AddSinew();
        collection.AddSinewMessaging(builder =>
        {
            builder.ServiceName = "orders";
            builder.UseInMemoryStore();
            builder.UseInMemoryTransport();
            builder.AddContract(PublishingJsonContext.Default.OrderShipped, destination: "shipping", orderingKey: e => e.OrderId.ToString());
            configure?.Invoke(builder);
        });

        // The last registration wins: the wrappers replace the plain store and transport the builder registered.
        collection.AddSingleton<IMessageStore>(crashing);
        collection.AddSingleton<ITransport>(transport);
        services?.Invoke(collection);

        return new OutboxApp(collection.BuildServiceProvider(validateScopes: true), time, inner, crashing, transport, broker, meters);
    }

    /// <summary>Disposes the receiver when the app is disposed, so it keeps delivering for the whole test.</summary>
    public void Track(IAsyncDisposable receiver) => _receivers.Add(receiver);

    public OutboxRelay CreateRelay(string instance) =>
        new(Store, Transport, Time, new RelayOptions { Instance = instance, Shards = Stager.Shards }, Meters);

    /// <summary>Claims every due row of shard 0 under a high fence: what is still in the outbox, committed and unsent.</summary>
    public async Task<IReadOnlyList<ClaimedOutboxMessage>> ClaimAllAsync() =>
        await Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 100, TimeSpan.FromMinutes(1)), CancellationToken.None);

    public async Task<CollectingSink> ListenAsync(string destination, Func<IncomingEnvelope, SettlementDecision>? decide = null)
    {
        var sink = new CollectingSink(decide);
        var receiver = await Broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "test", Source = destination, MaxInFlight = 1 }, sink, CancellationToken.None);
        await receiver.StartAsync(CancellationToken.None);
        _receivers.Add(receiver);
        return sink;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var receiver in _receivers)
        {
            await receiver.DisposeAsync();
        }

        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
        Measure.Dispose();
        Meters.Dispose();
    }
}
