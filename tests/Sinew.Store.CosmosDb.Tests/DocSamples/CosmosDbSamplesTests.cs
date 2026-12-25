using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Azure.Identity;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.Store.CosmosDb.Tests.DocSamples;

public class CosmosDbSamplesTests(CosmosEmulatorFixture emulator)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_registration_sample_uses_the_store_and_adds_a_startup_check()
    {
        var services = new ServiceCollection();
        CosmosDbSamples.AddOrderMessaging(services, new DefaultAzureCredential());
        await using var provider = services.BuildServiceProvider(validateScopes: true);

        Assert.IsType<CosmosDbMessageStore>(provider.GetRequiredService<IMessageStore>());
        Assert.Single(provider.GetServices<IHostedService>().OfType<CosmosDbStartupCheck>());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task The_container_and_order_samples_write_the_order_and_its_message_together()
    {
        var database = (await emulator.Client.CreateDatabaseAsync("samples-" + Guid.NewGuid().ToString("N"), cancellationToken: Ct)).Database;
        await CosmosDbSamples.CreateContainerAsync(database, Ct);
        var services = new ServiceCollection();
        services.AddSinewMessaging(m =>
        {
            m.UseCosmosDb(_ => emulator.Client, database.Id, "messaging");
            m.UseInMemoryTransport();
            m.AddContract(OrdersJsonContext.Default.OrderPlaced, destination: "orders");
        });
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<CosmosDbMessageStore>();

        await CosmosDbSamples.PlaceOrderAsync(store, provider.GetRequiredService<MessageStager>(), "order-1", Ct);

        var order = await database.GetContainer("messaging").ReadItemAsync<Dictionary<string, object>>("order-1", new PartitionKey("sinew"), cancellationToken: Ct);
        Assert.Equal(HttpStatusCode.OK, order.StatusCode);
        Assert.Equal(1, (await store.GetOutboxBacklogAsync(Ct)).Pending);
        await database.DeleteAsync(cancellationToken: Ct);
    }
}
