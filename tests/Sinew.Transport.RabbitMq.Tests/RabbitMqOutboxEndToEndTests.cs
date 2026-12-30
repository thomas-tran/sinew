using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;

namespace Sinew.Transport.RabbitMq.Tests;

[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity);

[JsonSerializable(typeof(OrderPlaced))]
internal sealed partial class EndToEndJson : JsonSerializerContext
{
}

/// <summary>A staged event travels the outbox relay and a RabbitMQ queue to a <see cref="MessageConsumer"/>, which handles it once.</summary>
[Trait("Category", "Integration")]
public sealed class RabbitMqOutboxEndToEndTests(RabbitMqFixture broker)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Handled : IDisposable
    {
        private readonly SemaphoreSlim _settled = new(0);
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        public OrderPlaced? Last { get; private set; }

        public void Record(OrderPlaced order)
        {
            Last = order;
            Interlocked.Increment(ref _runs);
        }

        public void Settled() => _settled.Release();

        public Task WaitAsync(CancellationToken ct) => _settled.WaitAsync(ct);

        public void Dispose() => _settled.Dispose();
    }

    private sealed class SettledSignal(IMessageSink inner, Handled handled) : IMessageSink
    {
        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            var decision = await inner.OnMessageAsync(envelope, ct);
            handled.Settled();
            return decision;
        }
    }

    private ServiceProvider ComposeFanOut(string destination, Handled handled, TimeProvider time)
    {
        var services = new ServiceCollection();
        services.AddSingleton(handled);
        services.AddSingleton(time);
        services.AddSinewMessaging(messaging =>
        {
            messaging.ServiceName = "shop";
            messaging.UseInMemoryStore();
            // #region require-bound-queue
            messaging.UseRabbitMq(broker.Uri, options => options.Exchange(destination).RequireBoundQueue(destination));
            // #endregion require-bound-queue
            messaging.AddContract(EndToEndJson.Default.OrderPlaced, destination: destination);
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    private ServiceProvider Compose(string destination, Handled handled, Action<SinewMessagingBuilder>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(handled);
        // #region register
        services.AddSinewMessaging(messaging =>
        {
            messaging.ServiceName = "shop";
            messaging.UseInMemoryStore();
            messaging.UseRabbitMq(broker.Uri, options => options.Queue(destination));
            messaging.AddContract(EndToEndJson.Default.OrderPlaced, destination: destination);
            configure?.Invoke(messaging);
        });
        // #endregion register
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static MessageConsumer Consumer(IServiceProvider services, Handled handled, int failFirst)
    {
        var options = new MessageConsumerOptions { Name = "inventory", RetryBaseDelay = TimeSpan.FromMilliseconds(100), RetryMaxDelay = TimeSpan.FromSeconds(1) };
        return new MessageConsumer(
                services.GetRequiredService<IMessageStore>(),
                services.GetRequiredService<MessageSerializer>(),
                services.GetRequiredService<MessageStager>(),
                services.GetRequiredService<TimeProvider>(),
                options)
            .Handle<OrderPlaced>((order, context, _) =>
            {
                if (context.DeliveryCount <= failFirst)
                {
                    throw new InvalidOperationException("The inventory system is unavailable.");
                }

                handled.Record(order);
                return ValueTask.CompletedTask;
            });
    }

    private static async Task<Guid> PlaceAsync(IServiceProvider services, CancellationToken ct)
    {
        var store = services.GetRequiredService<IMessageStore>();
        var stager = services.GetRequiredService<MessageStager>();
        await using var transaction = await store.BeginTransactionAsync(ct);
        var orderId = Guid.CreateVersion7();
        await stager.StageAsync(transaction, new OrderPlaced(orderId, "SKU-1", 2), ct: ct);
        await transaction.CommitAsync(ct);
        return orderId;
    }

    private static async Task<IReceiver> SubscribeAsync(IServiceProvider services, string destination, MessageConsumer consumer, Handled handled)
    {
        // #region subscribe
        var receiver = await services.GetRequiredService<RabbitMqTransport>().CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "inventory", Source = destination, MaxInFlight = 4 }, new SettledSignal(consumer, handled), Ct);
        await receiver.StartAsync(Ct);
        // #endregion subscribe
        return receiver;
    }

    [Fact]
    public async Task A_staged_event_is_relayed_through_the_queue_and_handled_once()
    {
        var destination = RabbitMqFixture.NewQueueName();
        using var handled = new Handled();
        await using var provider = Compose(destination, handled);
        await using var receiver = await SubscribeAsync(provider, destination, Consumer(provider, handled, failFirst: 0), handled);

        var orderId = await PlaceAsync(provider, Ct);
        var first = await provider.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);
        await handled.WaitAsync(Ct);
        var second = await provider.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);

        Assert.Equal(1, first.Sent);
        Assert.Equal(0, second.Sent);
        Assert.Equal(1, handled.Runs);
        Assert.Equal(orderId, handled.Last!.OrderId);
    }

    [Fact]
    public async Task An_event_for_an_exchange_that_requires_a_bound_queue_stays_in_the_outbox_until_a_consumer_binds_one()
    {
        var destination = RabbitMqFixture.NewQueueName();
        using var handled = new Handled();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var provider = ComposeFanOut(destination, handled, time);
        var relay = provider.GetRequiredService<OutboxRelay>();
        var orderId = await PlaceAsync(provider, Ct);

        var before = await relay.RunOnceAsync(Ct);
        Assert.Equal(new RelayCycleResult(Sent: 0, Released: 1, LeasesLost: 0), before);

        await using var receiver = await SubscribeAsync(provider, destination, Consumer(provider, handled, failFirst: 0), handled);
        time.Advance(TimeSpan.FromMinutes(1));
        var after = await relay.RunOnceAsync(Ct);
        await handled.WaitAsync(Ct);

        Assert.Equal(1, after.Sent);
        Assert.Equal(orderId, handled.Last!.OrderId);
    }

    /// <summary>The host starts its relay before its receivers, so the first send may create the queue.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_ordered_subscription_starts_on_a_queue_its_relay_created_only_when_the_relay_keeps_order(bool keepOrder)
    {
        var destination = RabbitMqFixture.NewQueueName();
        using var handled = new Handled();
        await using var provider = Compose(destination, handled, messaging => _ = keepOrder ? messaging.KeepOrder(destination) : messaging);
        await PlaceAsync(provider, Ct);
        await provider.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);

        async Task ReceiveAsync()
        {
            await using var receiver = await provider.GetRequiredService<RabbitMqTransport>().CreateReceiverAsync(
                new SubscriptionDescriptor { Subscription = "inventory", Source = destination, Ordered = true },
                new SettledSignal(Consumer(provider, handled, failFirst: 0), handled),
                Ct);
            await receiver.StartAsync(Ct);
            await handled.WaitAsync(Ct);
        }

        if (keepOrder)
        {
            await ReceiveAsync();
        }
        else
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(ReceiveAsync);
            Assert.Contains("agree on ordering", failure.Message, StringComparison.Ordinal);
        }

        Assert.Equal(keepOrder ? 1 : 0, handled.Runs);
    }

    [Fact]
    public async Task A_handler_that_fails_once_is_retried_through_the_retry_queue_and_then_succeeds()
    {
        var destination = RabbitMqFixture.NewQueueName();
        using var handled = new Handled();
        await using var provider = Compose(destination, handled);
        await using var receiver = await SubscribeAsync(provider, destination, Consumer(provider, handled, failFirst: 1), handled);

        await PlaceAsync(provider, Ct);
        await provider.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);
        await handled.WaitAsync(Ct);
        await handled.WaitAsync(Ct);

        Assert.Equal(1, handled.Runs);
    }
}
