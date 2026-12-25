using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.Store.CosmosDb.Tests;

[Message("orders.order-placed")]
public sealed record OrderPlaced(string OrderId, int Quantity) : IIntegrationEvent;

public sealed class OrderProbe
{
    public TaskCompletionSource Handled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class ReserveStockHandler(StoreTransactionAccessor transactions, OrderProbe probe) : IEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(OrderPlaced evt, CancellationToken ct)
    {
        var transaction = (CosmosDbStoreTransaction)transactions.Current!;
        transaction.Enlist(batch => batch.PatchItem("stock-1", [PatchOperation.Increment("/count", -evt.Quantity)]));
        probe.Handled.TrySetResult();
        return default;
    }
}

[JsonSerializable(typeof(OrderPlaced))]
internal sealed partial class OrdersJsonContext : JsonSerializerContext;

[Trait("Category", "Integration")]
public sealed class CosmosHostTests(CosmosEmulatorFixture emulator)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_message_staged_with_a_business_write_is_relayed_and_handled_once_with_another()
    {
        var test = await TestStore.CreateAsync(emulator, TimeProvider.System, Ct);
        await test.Container.CreateItemAsync(new Stock { Id = "stock-1", Pk = test.Options.Partition, Count = 5 }, test.PartitionKey, cancellationToken: Ct);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSinew().AddCosmosDbStoreTestsModule();
        builder.Services.AddSingleton<OrderProbe>();
        builder.Services.AddSinewMessaging(m =>
        {
            m.UseCosmosDb(_ => emulator.Client, emulator.Database.Id, TestStore.ContainerId, o => o.Partition = test.Options.Partition);
            m.UseInMemoryTransport();
            m.AddContract(OrdersJsonContext.Default.OrderPlaced, destination: "orders");
            m.Subscribe("orders", "stock");
            m.UseHost();
        });
        using var host = builder.Build();
        await host.StartAsync(Ct);
        var store = host.Services.GetRequiredService<CosmosDbMessageStore>();

        await TestStore.CommitAsync(store, async tx =>
        {
            tx.Enlist(batch => batch.CreateItem(new Stock { Id = "order-1", Pk = test.Options.Partition, Count = 2 }));
            await host.Services.GetRequiredService<MessageStager>().StageAsync(tx, new OrderPlaced("order-1", 2), null, Ct);
        }, Ct);
        await host.Services.GetRequiredService<OrderProbe>().Handled.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // The handler returned before its transaction committed; stopping the host lets both the consumer and the relay finish.
        await host.StopAsync(Ct);
        Assert.Equal(3, (await test.Container.ReadItemAsync<Stock>("stock-1", test.PartitionKey, cancellationToken: Ct)).Resource.Count);
        Assert.Equal(0, (await test.Store.GetOutboxBacklogAsync(Ct)).Pending);
    }
}
