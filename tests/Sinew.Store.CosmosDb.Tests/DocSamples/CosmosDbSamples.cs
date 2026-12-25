using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.Store.CosmosDb.Tests.DocSamples;

/// <summary>Samples that the Cosmos DB guide page includes. They are compiled and run by <see cref="CosmosDbSamplesTests"/>.</summary>
internal static class CosmosDbSamples
{
    #region register-cosmos-db
    public static IServiceCollection AddOrderMessaging(IServiceCollection services, TokenCredential credential) =>
        services.AddSinewMessaging(messaging =>
        {
            // The database and the container must exist. The identity needs Cosmos DB Built-in Data Contributor on the container.
            messaging.UseCosmosDb(new Uri("https://shop.documents.azure.com"), "shop", "messaging", credential);
            messaging.UseInMemoryTransport();
            messaging.AddContract(OrdersJsonContext.Default.OrderPlaced, destination: "orders");
        });
    #endregion register-cosmos-db

    #region create-container
    public static Task CreateContainerAsync(Database database, CancellationToken ct) =>
        CosmosDbSchema.CreateIfNotExistsAsync(database, "messaging", throughput: ThroughputProperties.CreateAutoscaleThroughput(4000), ct: ct);
    #endregion create-container

    #region enlist
    public static async Task PlaceOrderAsync(CosmosDbMessageStore store, MessageStager stager, string orderId, CancellationToken ct)
    {
        await using var transaction = (CosmosDbStoreTransaction)await store.BeginTransactionAsync(ct);

        // The document has the partition key value of the store, or the batch is refused.
        var order = new { id = orderId, pk = "sinew", status = "placed" };
        transaction.Enlist(batch => batch.CreateItem(order));
        await stager.StageAsync(transaction, new OrderPlaced(orderId, 1), null, ct);
        await transaction.CommitAsync(ct);
    }
    #endregion enlist
}
