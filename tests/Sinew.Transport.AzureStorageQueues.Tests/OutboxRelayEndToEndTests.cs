using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Queues;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;
using StorageQueuesShop;

namespace Sinew.Transport.AzureStorageQueues.Tests;

/// <summary>
/// samples/StorageQueuesShop against Azurite: staged event, outbox relay, queue, MessageConsumer. The sample prefixes every queue
/// with <c>shop-</c>, so tests share the container by clearing the one queue the sample uses before they start.
/// </summary>
[Trait("Category", "Integration")]
[Collection(ShopQueueCollection.Name)]
public sealed class OutboxRelayEndToEndTests(AzuriteFixture azurite)
{
    private const string Queue = "shop-" + ShopServices.OrdersDestination;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // These tests share one queue name, so they must not run in parallel with each other.
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    private async Task<ServiceProvider> StartAsync(Action<MessageConsumerOptions>? configureConsumer = null)
    {
        await OneAtATime.WaitAsync(Ct);
        var raw = azurite.RawQueue(Queue);
        await raw.CreateIfNotExistsAsync(cancellationToken: Ct);
        await raw.ClearMessagesAsync(Ct);
        return new ServiceCollection().AddShop(azurite.ConnectionString, configureConsumer).BuildServiceProvider(validateScopes: true);
    }

    private async Task<long> QueueCountAsync() => (await azurite.RawQueue(Queue).GetPropertiesAsync(Ct)).Value.ApproximateMessagesCount;

    [Fact]
    public async Task A_staged_order_travels_through_the_relay_and_the_queue_and_the_consumer_reserves_stock_once()
    {
        await using var provider = await StartAsync();
        try
        {
            await using var receiver = await Inventory.SubscribeAsync(provider, Ct);
            var ledger = provider.GetRequiredService<InventoryLedger>();

            await Orders.PlaceAsync(provider, "SKU-1", 2, Ct);
            var relayed = await provider.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);
            await ledger.WaitForAsync(1, Ct);

            Assert.Equal(1, relayed.Sent);
            Assert.Equal(1, ledger.ReservedOrders);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    [Fact]
    public async Task A_second_relay_cycle_sends_nothing_more()
    {
        await using var provider = await StartAsync();
        try
        {
            await using var receiver = await Inventory.SubscribeAsync(provider, Ct);
            var relay = provider.GetRequiredService<OutboxRelay>();

            await Orders.PlaceAsync(provider, "SKU-1", 1, Ct);
            var first = await relay.RunOnceAsync(Ct);
            var second = await relay.RunOnceAsync(Ct);
            await provider.GetRequiredService<InventoryLedger>().WaitForAsync(1, Ct);

            Assert.Equal(1, first.Sent);
            Assert.Equal(0, second.Sent);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    [Fact]
    public async Task A_handler_that_fails_twice_is_retried_by_the_queues_dequeue_count_and_reserves_once_on_the_third_delivery()
    {
        await using var provider = await StartAsync();
        try
        {
            var ledger = provider.GetRequiredService<InventoryLedger>();
            ledger.SucceedFromDelivery = 3;
            await using var receiver = await Inventory.SubscribeAsync(provider, Ct);

            await Orders.PlaceAsync(provider, "SKU-1", 2, Ct);
            await provider.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);
            await ledger.WaitForAsync(3, Ct);

            Assert.Equal(3, ledger.HandlerRuns);
            Assert.Equal(1, ledger.ReservedOrders);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    [Fact]
    public async Task A_handler_that_never_succeeds_is_rejected_at_the_delivery_limit_and_the_message_is_deleted_not_dead_lettered()
    {
        await using var provider = await StartAsync(o => o.MaxDeliveryAttempts = 2);
        try
        {
            var ledger = provider.GetRequiredService<InventoryLedger>();
            ledger.SucceedFromDelivery = int.MaxValue;
            var receiver = await Inventory.SubscribeAsync(provider, Ct);

            await Orders.PlaceAsync(provider, "SKU-1", 2, Ct);
            await provider.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);
            await ledger.WaitForAsync(2, Ct);
            await receiver.StopAsync(new DrainOptions(TimeSpan.FromSeconds(10)), Ct);
            await receiver.DisposeAsync();

            Assert.Equal(2, ledger.HandlerRuns);
            Assert.Equal(0, ledger.ReservedOrders);
            Assert.Equal(0, await QueueCountAsync());
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    [Fact]
    public async Task A_message_the_queue_delivers_twice_is_handled_once_because_of_the_inbox()
    {
        await using var provider = await StartAsync();
        try
        {
            await Orders.PlaceAsync(provider, "SKU-1", 2, Ct);
            await provider.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);
            await DuplicateTheQueuedMessageAsync();
            Assert.Equal(2, await QueueCountAsync());
            var ledger = provider.GetRequiredService<InventoryLedger>();

            await using var receiver = await Inventory.SubscribeAsync(provider, Ct);
            await ledger.WaitForAsync(2, Ct);

            Assert.Equal(1, ledger.HandlerRuns);
            Assert.Equal(1, ledger.ReservedOrders);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    /// <summary>What a relay that crashed after sending and before marking the row does on its next cycle: the same message again.</summary>
    private async Task DuplicateTheQueuedMessageAsync()
    {
        var encoded = new QueueClient(azurite.ConnectionString, Queue, new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 });
        var message = (await encoded.PeekMessagesAsync(1, Ct)).Value.Single();
        await encoded.SendMessageAsync(message.Body, cancellationToken: Ct);
    }

    [Fact]
    public async Task The_sample_registers_the_transport_under_its_default_name_and_declares_its_limits()
    {
        await using var provider = await StartAsync();
        try
        {
            var transport = provider.GetRequiredService<ITransport>();

            Assert.Equal("storage-queues", transport.Name);
            Assert.IsType<AzureStorageQueuesTransport>(transport);
            Assert.Same(transport, provider.GetRequiredService<AzureStorageQueuesTransport>());
            Assert.False(transport.Capabilities.NativeDeadLetter);
        }
        finally
        {
            OneAtATime.Release();
        }
    }
}
