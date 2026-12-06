using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.Interop.Tests;

// Synthetic fixtures, as in InteropAcceptanceTests: the property name "Diagnostic-Id" is the one the Azure Service Bus client writes,
// but no recording of a real partner message was used.

/// <summary>SG-13 with the plain-properties profile: the trace context goes to the property the adopter configures.</summary>
public sealed class TraceContextTests : IDisposable
{
    private const string Property = "Diagnostic-Id";

    private readonly ConcurrentQueue<Activity> _stopped = new();
    private readonly ActivityListener _listener;

    public TraceContextTests()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Sinew",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _stopped.Enqueue,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _listener.Dispose();

    private sealed class Sink : IMessageSink
    {
        public ConcurrentQueue<IncomingEnvelope> Deliveries { get; } = new();

        public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            Deliveries.Enqueue(envelope);
            return new ValueTask<SettlementDecision>(SettlementDecision.Complete);
        }
    }

    private static ServiceProvider Provider(string? businessKeyProperty = null)
    {
        var options = new PlainPropertiesOptions { ProducerName = "shop-orders" };
        if (businessKeyProperty is not null)
        {
            options.BusinessKeyProperties.Add(businessKeyProperty);
        }

        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
        return new ServiceCollection()
            .AddSingleton<TimeProvider>(time)
            .AddSinew()
            .AddSinewMessaging(messaging =>
            {
                messaging.ServiceName = "orders";
                messaging.UseInMemoryStore();
                messaging.UseInMemoryTransport();
                messaging.AddContract(InteropJsonContext.Default.OrderPlaced, destination: "orders");
                messaging.UseWireProfile(new PlainPropertiesProfile(options, time));
                messaging.ConfigureTraceContext(o => o.TraceParentProperty = Property);
            })
            .BuildServiceProvider(validateScopes: true);
    }

    private static async Task<IncomingEnvelope> PublishAsync(ServiceProvider provider, OrderPlaced message, Sink sink)
    {
        var transport = provider.GetRequiredService<InMemoryTransport>();
        await using var receiver = await transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "partner", Source = "orders", MaxInFlight = 1 }, sink, Ct);
        await receiver.StartAsync(Ct);
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));

        await scope.ServiceProvider.GetRequiredService<IDirectPublisher>().PublishAsync(message, ct: Ct);

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (sink.Deliveries.IsEmpty)
        {
            await Task.Delay(1, guard.Token);
        }

        return sink.Deliveries.Single();
    }

    [Fact]
    public async Task Plain_properties_carry_the_trace_context_in_the_configured_property_and_keep_every_other_property()
    {
        await using var provider = Provider();

        var delivered = await PublishAsync(provider, new OrderPlaced("SO-1", "sku-1", 2), new Sink());

        var publish = Assert.Single(_stopped, a => a.OperationName == "publish orders");
        Assert.Equal(publish.Id, delivered.Headers[Property]);
        Assert.DoesNotContain("traceparent", delivered.Headers.Keys);
        Assert.Equal("shop-orders", delivered.Headers["Producer"]);
        Assert.Equal("SO-1", delivered.Headers["OrderNumber"]);
    }

    [Fact]
    public async Task A_business_key_named_like_the_trace_property_is_refused_before_anything_is_sent()
    {
        await using var provider = Provider();
        var sink = new Sink();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await scope.ServiceProvider.GetRequiredService<IDirectPublisher>().PublishAsync(
                new OrderPlaced("SO-1", "sku-1", 2),
                new StageOptions { BusinessKey = new BusinessKey(Property, "SO-1") },
                Ct));

        Assert.Contains(Property, failure.Message, StringComparison.Ordinal);
        Assert.Empty(sink.Deliveries);
    }
}
