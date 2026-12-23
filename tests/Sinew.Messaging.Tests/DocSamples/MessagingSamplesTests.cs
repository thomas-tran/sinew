using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging.Tests.Checkout;
using Sinew.Messaging.Tests.Hosting;

namespace Sinew.Messaging.Tests.DocSamples;

public class MessagingSamplesTests
{
    [Fact]
    public void The_sample_contract_registry_accepts_the_documented_messages()
    {
        var serializer = new MessageSerializer(MessagingSamples.BuildContracts(), TimeProvider.System, new MessageSerializerOptions { ServiceName = "orders" });

        var message = serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1));

        Assert.Equal("orders", message.Destination);
    }

    [Fact]
    public async Task The_staged_order_reaches_the_inventory_consumer_through_the_relay_and_the_consumer_stages_a_reservation()
    {
        await using var shop = new ShopHarness();
        var consumer = MessagingSamples.CreateInventoryConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time);
        await using var receiver = await MessagingSamples.SubscribeAsync(shop.Broker, consumer, TestContext.Current.CancellationToken);
        var orderId = Guid.NewGuid();

        await MessagingSamples.PlaceOrderAsync(shop.Store, shop.Stager, new OrderPlaced(orderId, "SKU-1", 2), TestContext.Current.CancellationToken);
        await MessagingSamples.CreateRelay(shop.Store, shop.Broker, shop.Time).RunOnceAsync(TestContext.Current.CancellationToken);

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var fence = 10L;
        OutboxMessage? reservation = null;
        while (reservation is null)
        {
            var rows = await shop.Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", fence++, 50, TimeSpan.FromMinutes(1)), guard.Token);
            reservation = rows.Select(r => r.Message).FirstOrDefault(m => m.MessageType == "inventory.reserve-stock");
            await Task.Delay(10, guard.Token);
        }

        Assert.Equal("inventory", reservation.Destination);
    }

    [Fact]
    public async Task The_sample_orders_consumer_starts_a_checkout_saga()
    {
        await using var shop = new ShopHarness(contracts: CheckoutContracts.Registry());
        var consumer = MessagingSamples.CreateOrdersConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time);
        var orderId = Guid.NewGuid();
        var message = shop.Serializer.Serialize(new OrderPlaced(orderId, "SKU-1", 1));

        var decision = await consumer.OnMessageAsync(new IncomingEnvelope
        {
            Headers = CloudEventsHeaders.Write(message.Header),
            Payload = message.Payload,
            DeliveryCount = 1,
            Received = null!,
        }, TestContext.Current.CancellationToken);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        await using var transaction = await shop.Store.BeginTransactionAsync(TestContext.Current.CancellationToken);
        var saga = await transaction.LoadSagaAsync(new SagaKey(null, CheckoutSaga.Name, orderId.ToString("D")), TestContext.Current.CancellationToken);
        Assert.Equal(SagaStatus.Active, saga?.Status);
    }

    [Fact]
    public async Task The_checkout_saga_and_the_schedules_run_in_the_host_as_the_guide_shows()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(
            shared,
            messaging =>
            {
                MessagingSamples.AddCheckoutSaga(messaging);
                MessagingSamples.RunSchedulesInTheHost(messaging);
            },
            subscribe: false);

        await app.StartAsync(TestContext.Current.CancellationToken);
        var receiver = Assert.Single(app.Services.GetRequiredService<ReceiverMonitor>().Snapshot());
        await app.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal("checkout", receiver.Consumer);
    }
}
