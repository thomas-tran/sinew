using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging.Tests.Hosting;

namespace Sinew.Messaging.Tests.DocSamples;

public class BatchOrderingSamplesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_batch_sample_starts_a_host_and_its_handler_receives_a_published_message()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(
            shared,
            messaging => BatchOrderingSamples.ReceiveShipmentsInBatches(messaging, new ServiceCollection()),
            subscribe: false,
            services: services => services.AddScoped<IBatchHandler<ShipmentBooked>, BatchOrderingSamples.ShipmentBatchImporter>());
        await app.StartAsync(Ct);

        var stager = app.Services.GetRequiredService<MessageStager>();
        await using (var transaction = await app.Store.BeginTransactionAsync(Ct))
        {
            await stager.StageAsync(transaction, new ShipmentBooked(Guid.NewGuid(), "DHL"), null, Ct);
            await transaction.CommitAsync(Ct);
        }

        // The sample's MaxWait is one second; the clock moves forward until the follow-up message it stages exists.
        await shared.WithClockAsync(() => shared.Measure.Sum("sinew.consumer.handled", "sinew.outcome", "success") == 1);
        await app.StopAsync(Ct);
    }

    [Fact]
    public async Task The_ordered_sample_starts_a_host()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, BatchOrderingSamples.ReceiveShipmentsInOrderPerOrder, subscribe: false);

        await app.StartAsync(Ct);
        await app.StopAsync(Ct);
    }

    [Fact]
    public void The_declared_key_is_the_order_id()
    {
        var serializer = new MessageSerializer(BatchOrderingSamples.ContractsWithOrderingKey(), TimeProvider.System, new MessageSerializerOptions { ServiceName = "shipping" });
        var order = Guid.NewGuid();

        var message = serializer.Serialize(new ShipmentBooked(order, "DHL"));

        Assert.Equal(order.ToString(), message.Header.OrderingKey);
    }
}
