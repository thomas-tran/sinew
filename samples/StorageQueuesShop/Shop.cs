using System;
using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Messaging;
using Sinew.Transport.AzureStorageQueues;

namespace StorageQueuesShop;

// #region order-placed-contract
// The wire name and version identify the contract between services. Keep the payload small: a Storage Queues message holds
// 48 KiB of headers and payload, and there is no claim check yet for anything larger.
[Message("orders.order-placed", Version = 1)]
public sealed record OrderPlaced(Guid OrderId, string Sku, int Quantity);
// #endregion order-placed-contract

[JsonSerializable(typeof(OrderPlaced))]
internal sealed partial class ShopJson : JsonSerializerContext
{
}

/// <summary>What the inventory consumer has done. Counts settled deliveries so a caller can wait for them without sleeping.</summary>
public sealed class InventoryLedger : IDisposable
{
    private readonly ConcurrentDictionary<Guid, int> _reservations = new();
    private readonly SemaphoreSlim _settled = new(0);
    private int _handlerRuns;

    /// <summary>The orders that have a reservation.</summary>
    public int ReservedOrders => _reservations.Count;

    /// <summary>How many times the handler body ran, including runs that failed.</summary>
    public int HandlerRuns => Volatile.Read(ref _handlerRuns);

    /// <summary>Handler runs fail while the delivery count is below this. 1 (the default) never fails; for failure demonstrations.</summary>
    public int SucceedFromDelivery { get; set; } = 1;

    public void Reserve(OrderPlaced order, int deliveryCount)
    {
        Interlocked.Increment(ref _handlerRuns);
        if (deliveryCount < SucceedFromDelivery)
        {
            throw new InvalidOperationException("The inventory system is unavailable.");
        }

        _reservations[order.OrderId] = order.Quantity;
    }

    public void Settled() => _settled.Release();

    public async Task WaitForAsync(int deliveries, CancellationToken ct)
    {
        for (var i = 0; i < deliveries; i++)
        {
            await _settled.WaitAsync(ct);
        }
    }

    public void Dispose() => _settled.Dispose();
}

public static class ShopServices
{
    /// <summary>The queue the OrderPlaced contract is sent to, before the prefix. Lower-case, so it is a valid queue name as written.</summary>
    public const string OrdersDestination = "orders";

    // #region register-shop
    public static IServiceCollection AddShop(this IServiceCollection services, string storageConnectionString, Action<MessageConsumerOptions>? configureConsumer = null)
    {
        services.AddSingleton<InventoryLedger>();
        services.AddSingleton(configureConsumer ?? (_ => { }));

        services.AddSinewMessaging(messaging =>
        {
            messaging.ServiceName = "shop";
            messaging.UseInMemoryStore();
            messaging.UseAzureStorageQueues(storageConnectionString, queues => queues.QueueNamePrefix = "shop-");
            messaging.AddContract(ShopJson.Default.OrderPlaced, destination: OrdersDestination);
        });
        return services;
    }
    // #endregion register-shop
}

public static class Orders
{
    // #region place-order
    // The order and its event are staged in one store transaction: the event is sent only if the transaction commits.
    public static async Task<Guid> PlaceAsync(IServiceProvider services, string sku, int quantity, CancellationToken ct)
    {
        var store = services.GetRequiredService<IMessageStore>();
        var stager = services.GetRequiredService<MessageStager>();
        await using var transaction = await store.BeginTransactionAsync(ct);
        var orderId = Guid.CreateVersion7();
        await stager.StageAsync(transaction, new OrderPlaced(orderId, sku, quantity), ct: ct);
        await transaction.CommitAsync(ct);
        return orderId;
    }
    // #endregion place-order
}

public static class Inventory
{
    // #region inventory-consumer
    // The handler runs in one transaction with the inbox record, so a message the queue delivers twice is handled once.
    // The delivery count is the queue's dequeue count; at MaxDeliveryAttempts the consumer rejects the message, which on
    // Storage Queues deletes it, because the service has no dead-letter queue.
    public static MessageConsumer CreateConsumer(IServiceProvider services)
    {
        var options = new MessageConsumerOptions { Name = "inventory", RetryBaseDelay = TimeSpan.FromSeconds(1), RetryMaxDelay = TimeSpan.FromSeconds(5) };
        services.GetRequiredService<Action<MessageConsumerOptions>>()(options);
        var ledger = services.GetRequiredService<InventoryLedger>();
        return new MessageConsumer(
                services.GetRequiredService<IMessageStore>(),
                services.GetRequiredService<MessageSerializer>(),
                services.GetRequiredService<MessageStager>(),
                services.GetRequiredService<TimeProvider>(),
                options)
            .Handle<OrderPlaced>((order, context, _) =>
            {
                ledger.Reserve(order, context.DeliveryCount);
                return ValueTask.CompletedTask;
            });
    }
    // #endregion inventory-consumer

    // #region subscribe-inventory
    public static async Task<IReceiver> SubscribeAsync(IServiceProvider services, CancellationToken ct)
    {
        var sink = new ProgressSink(CreateConsumer(services), services.GetRequiredService<InventoryLedger>());
        var receiver = await services.GetRequiredService<AzureStorageQueuesTransport>().CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "inventory", Source = ShopServices.OrdersDestination, MaxInFlight = 4 }, sink, ct);
        await receiver.StartAsync(ct);
        return receiver;
    }
    // #endregion subscribe-inventory

    // Signals after the consumer has decided, never before.
    private sealed class ProgressSink(IMessageSink inner, InventoryLedger ledger) : IMessageSink
    {
        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            var decision = await inner.OnMessageAsync(envelope, ct);
            ledger.Settled();
            return decision;
        }
    }
}
