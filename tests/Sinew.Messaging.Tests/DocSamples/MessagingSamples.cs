using System;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging.Tests.Checkout;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.DocSamples;

/// <summary>Samples that the messaging guide pages include. They are compiled and run by <see cref="MessagingSamplesTests"/>, so a rename breaks the build, not a reader.</summary>
internal static class MessagingSamples
{
    #region register-contracts
    // Only registered contracts are accepted on receive; everything else is rejected before its payload is parsed.
    public static ContractRegistry BuildContracts() => new ContractRegistryBuilder()
        .Add("orders.order-placed", 1, ShopJsonContext.Default.OrderPlaced, destination: "orders",
            orderingKey: order => order.OrderId.ToString())
        .Add("inventory.reserve-stock", 1, ShopJsonContext.Default.ReserveStock, destination: "inventory")
        .Build();
    #endregion register-contracts

    #region stage-in-transaction
    // The message is written in the same transaction as the business data. If the transaction rolls back, nothing is sent.
    public static async Task<string> PlaceOrderAsync(IMessageStore store, MessageStager stager, OrderPlaced order, CancellationToken ct)
    {
        await using var transaction = await store.BeginTransactionAsync(ct);

        // Write the order row through the same transaction here.
        var messageId = await stager.StageAsync(transaction, order, new StageOptions { Tenant = "seller-42" }, ct);

        await transaction.CommitAsync(ct);
        return messageId;
    }
    #endregion stage-in-transaction

    #region run-relay
    // One relay per service instance. Instances share the work through per-shard leases.
    public static OutboxRelay CreateRelay(IMessageStore store, ITransport transport, TimeProvider time) =>
        new(store, transport, time, new RelayOptions
        {
            Instance = "orders-1",
            Shards = 4,
            BatchSize = 100,
            LeaseTtl = TimeSpan.FromSeconds(30),
        });

    // RunAsync polls until the token is cancelled. RunOnceAsync runs a single cycle, which is what tests use.
    public static Task RunRelayAsync(OutboxRelay relay, CancellationToken stopping) => relay.RunAsync(stopping);
    #endregion run-relay

    #region wire-consumer
    // The handler runs in one transaction with the dedupe record and the messages it stages.
    public static MessageConsumer CreateInventoryConsumer(IMessageStore store, MessageSerializer serializer, MessageStager stager, TimeProvider time)
    {
        var consumer = new MessageConsumer(store, serializer, stager, time, new MessageConsumerOptions { Name = "inventory" });
        consumer.Handle<OrderPlaced>(async (order, context, ct) =>
            await context.StageAsync(new ReserveStock(order.OrderId, order.Sku, order.Quantity), null, ct));
        return consumer;
    }
    #endregion wire-consumer

    #region subscribe
    // The consumer is the sink of a subscription. Messages are delivered after StartAsync.
    public static async Task<IReceiver> SubscribeAsync(ITransport transport, MessageConsumer consumer, CancellationToken ct)
    {
        var receiver = await transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "inventory", Source = "orders", MaxInFlight = 8 }, consumer, ct);
        await receiver.StartAsync(ct);
        return receiver;
    }
    #endregion subscribe

    #region subscribe-sagas
    // The host starts, restarts and drains the receiver. A saga's timeout comes back to it, so both name one destination.
    public static void AddCheckoutSaga(SinewMessagingBuilder messaging)
    {
        messaging.AddSagaTimeouts("orders");
        messaging.SubscribeSagas("orders", "checkout", sagas => sagas.Add(CheckoutSaga.Definition()), options => options.MaxInFlight = 4);
        messaging.UseHost();
    }
    #endregion subscribe-sagas

    #region host-recurring
    public static void RunSchedulesInTheHost(SinewMessagingBuilder messaging) =>
        messaging.UseHost(host => host.RunRecurring = true);
    #endregion host-recurring

    #region wire-saga
    // Every saga handler is registered on the consumer that listens to the saga's messages.
    public static MessageConsumer CreateOrdersConsumer(IMessageStore store, MessageSerializer serializer, MessageStager stager, TimeProvider time)
    {
        var consumer = new MessageConsumer(store, serializer, stager, time, new MessageConsumerOptions { Name = "orders" });
        new SagaHost(time, new SagaOptions { ConflictRetries = 3, NotFoundRetryWindow = TimeSpan.FromMinutes(2) })
            .Add(CheckoutSaga.Definition())
            .Register(consumer);
        return consumer;
    }
    #endregion wire-saga
}
