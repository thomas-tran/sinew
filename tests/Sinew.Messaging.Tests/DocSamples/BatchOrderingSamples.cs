using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging.Tests.Hosting;

namespace Sinew.Messaging.Tests.DocSamples;

/// <summary>Samples that the batch and ordered processing pages include. <see cref="BatchOrderingSamplesTests"/> starts hosts with them, so a rename breaks the build, not a reader.</summary>
internal static class BatchOrderingSamples
{
    #region batch-handler
    // One call for the whole batch. The batch transaction holds the inbox records, whatever this handler writes and whatever it stages.
    public sealed class ShipmentBatchImporter : IBatchHandler<ShipmentBooked>
    {
        public async ValueTask HandleAsync(MessageBatch<ShipmentBooked> batch, CancellationToken ct)
        {
            foreach (var item in batch)
            {
                // Each item carries its own context, so a follow-up message is staged with the right correlation and causation.
                await item.Context.StageAsync(new CustomerNotified(item.Message.OrderId), null, ct);
            }

            // Write the batch to your own store through batch.Transaction here: one bulk statement instead of one per message.
        }
    }
    #endregion batch-handler

    #region subscribe-batch
    public static void ReceiveShipmentsInBatches(SinewMessagingBuilder messaging, IServiceCollection services)
    {
        // The handler is resolved from DI in a scope of its own for every batch. The host fails at start if it is missing.
        services.AddScoped<IBatchHandler<ShipmentBooked>, ShipmentBatchImporter>();

        messaging.SubscribeBatch<ShipmentBooked>("shipping", "shipping-importer", batch =>
        {
            // A batch is handed over when it holds 200 messages or one second after its first message arrived, whichever is first.
            batch.MaxSize = 200;
            batch.MaxWait = TimeSpan.FromSeconds(1);

            // Two batches can run at once. The receiver then holds up to 400 messages, so the broker must allow that many unsettled.
            batch.MaxConcurrentBatches = 2;

            // On a failure, roll the batch back and run each message alone, so only the message that fails is retried.
            batch.IsolateFailures = true;
        });
    }
    #endregion subscribe-batch

    #region subscribe-ordered
    public static void ReceiveShipmentsInOrderPerOrder(SinewMessagingBuilder messaging)
    {
        // The ordering key comes from the contract (here the order ID). Messages of one key run one at a time, in the order the
        // transport delivered them; up to 8 different keys run at the same time.
        messaging.Subscribe("shipping", "shipping-ordered", subscription =>
        {
            subscription.OrderedByKey = true;
            subscription.MaxInFlight = 8;

            // A failed message is retried in this process, with these delays, while the next message of its key waits.
            // After 5 deliveries it is rejected and the key moves on.
            subscription.MaxDeliveryAttempts = 5;
            subscription.RetryBaseDelay = TimeSpan.FromSeconds(1);
        });
    }
    #endregion subscribe-ordered

    #region declare-key
    public static ContractRegistry ContractsWithOrderingKey() => new ContractRegistryBuilder()
        // The key is read when the message is staged. Staging with StageOptions.OrderingKey overrides it for one message.
        .Add("shipping.shipment-booked", 1, HostingJsonContext.Default.ShipmentBooked, destination: "shipping",
            orderingKey: shipment => shipment.OrderId.ToString())
        .Build();
    #endregion declare-key
}
