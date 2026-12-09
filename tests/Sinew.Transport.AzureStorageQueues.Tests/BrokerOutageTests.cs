using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;
using StorageQueuesShop;

namespace Sinew.Transport.AzureStorageQueues.Tests;

/// <summary>
/// Failure matrix, broker outage: the storage endpoint becomes unreachable while the relay sends and while a receiver polls, then comes back.
/// The real Azure SDK, the real transport, the relay and the consumer run against Azurite through <see cref="OutageProxy"/>. The expected
/// outcome in both cases: no message is lost, none is handled twice, and nobody has to restart anything.
/// </summary>
[Trait("Category", "Integration")]
[Collection(ShopQueueCollection.Name)]
public sealed class BrokerOutageTests(AzuriteFixture azurite)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(90);

    [Fact]
    public async Task A_relay_that_cannot_reach_the_queue_keeps_the_event_and_sends_it_once_when_the_queue_is_back()
    {
        await using var proxy = new OutageProxy(azurite.ConnectionString);
        await using var provider = new ServiceCollection().AddShop(proxy.ConnectionString).BuildServiceProvider(validateScopes: true);
        var queue = await EmptyQueueAsync();
        var relay = provider.GetRequiredService<OutboxRelay>();
        var ledger = provider.GetRequiredService<InventoryLedger>();
        await Orders.PlaceAsync(provider, "SKU-1", 2, Ct);

        proxy.Down();
        var duringOutage = await relay.RunOnceAsync(Ct);
        var queuedDuringOutage = (await queue.GetPropertiesAsync(Ct)).Value.ApproximateMessagesCount;

        proxy.Up();
        var recovered = await RunUntilSentAsync(relay);
        await using var receiver = await Inventory.SubscribeAsync(provider, Ct);
        await ledger.WaitForAsync(1, Ct);
        var afterRecovery = await relay.RunOnceAsync(Ct);

        Assert.Equal(0, duringOutage.Sent);
        Assert.Equal(1, duringOutage.Released);
        Assert.True(proxy.Refused > 0);
        Assert.Equal(0, queuedDuringOutage);
        Assert.Equal(1, recovered.Sent);
        Assert.Equal(0, afterRecovery.Sent);
        Assert.Equal(1, ledger.HandlerRuns);
        Assert.Equal(1, ledger.ReservedOrders);
    }

    [Fact]
    public async Task A_receiver_that_loses_the_queue_keeps_polling_and_delivers_what_arrives_after_the_queue_is_back()
    {
        await using var proxy = new OutageProxy(azurite.ConnectionString);
        await using var provider = new ServiceCollection().AddShop(proxy.ConnectionString).BuildServiceProvider(validateScopes: true);
        await EmptyQueueAsync();
        var relay = provider.GetRequiredService<OutboxRelay>();
        var ledger = provider.GetRequiredService<InventoryLedger>();
        await using var receiver = await Inventory.SubscribeAsync(provider, Ct);

        proxy.Down();
        await WaitUntilAsync(() => proxy.Refused >= 3);
        proxy.Up();
        await Orders.PlaceAsync(provider, "SKU-1", 2, Ct);
        await RunUntilSentAsync(relay);
        await ledger.WaitForAsync(1, Ct);

        Assert.Equal(1, ledger.HandlerRuns);
        Assert.Equal(1, ledger.ReservedOrders);
    }

    private async Task<Azure.Storage.Queues.QueueClient> EmptyQueueAsync()
    {
        var queue = azurite.RawQueue("shop-" + ShopServices.OrdersDestination);
        await queue.CreateIfNotExistsAsync(cancellationToken: Ct);
        await queue.ClearMessagesAsync(Ct);
        return queue;
    }

    private static async Task<RelayCycleResult> RunUntilSentAsync(OutboxRelay relay)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        guard.CancelAfter(Deadline);
        while (true)
        {
            var cycle = await relay.RunOnceAsync(guard.Token);
            if (cycle.Sent > 0)
            {
                return cycle;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), guard.Token);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        guard.CancelAfter(Deadline);
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), guard.Token);
        }
    }
}
