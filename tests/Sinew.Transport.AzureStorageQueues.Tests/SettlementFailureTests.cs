using System;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Queues;

namespace Sinew.Transport.AzureStorageQueues.Tests;

/// <summary>
/// Failure matrix: the queue service is unreachable at the moment the receiver deletes a message it handled. The failure is injected
/// into the real client's HTTP pipeline, so the receiver meets exactly the exception type the Azure SDK raises.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SettlementFailureTests(AzuriteFixture azurite)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Per-call position: the client's own retry policy runs after it, so the failure reaches the receiver at once instead of being retried away.
    private sealed class FailDeletesPolicy : HttpPipelinePolicy
    {
        private int _remaining;

        public void FailNext(int count = 1) => Volatile.Write(ref _remaining, count);

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            ThrowIfDeleteIsToFail(message);
            ProcessNext(message, pipeline);
        }

        public override ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            ThrowIfDeleteIsToFail(message);
            return ProcessNextAsync(message, pipeline);
        }

        private void ThrowIfDeleteIsToFail(HttpMessage message)
        {
            if (message.Request.Method == RequestMethod.Delete && message.Request.Uri.Path.Contains("/messages/", StringComparison.Ordinal)
                && Interlocked.Decrement(ref _remaining) >= 0)
            {
                throw new RequestFailedException(503, "The server is busy.", "ServerBusy", null);
            }
        }
    }

    [Fact]
    public async Task A_service_outage_while_deleting_a_handled_message_redelivers_it_after_the_visibility_timeout_and_the_receiver_keeps_going()
    {
        var outage = new FailDeletesPolicy();
        await using var harness = new StorageQueueHarness(azurite);
        await using var flaky = new AzureStorageQueuesTransport(
            "flaky",
            clientOptions =>
            {
                clientOptions.AddPolicy(outage, HttpPipelinePosition.PerCall);
                return new QueueServiceClient(azurite.ConnectionString, clientOptions);
            },
            harness.Options);
        var queue = AzuriteFixture.NewQueueName();
        var id = StorageQueueHarness.NewId();
        var listener = await harness.ListenAsync(queue, transport: flaky);
        outage.FailNext();

        await harness.SendAsync(queue, StorageQueueHarness.Envelope(id));
        var first = await listener.NextAsync();
        var again = await listener.NextAsync();

        // The delete never reached the service, so the message came back after its visibility timeout with a higher dequeue count.
        Assert.Equal(id, StorageQueueHarness.IdOf(first));
        Assert.Equal(id, StorageQueueHarness.IdOf(again));
        Assert.Equal(1, first.DeliveryCount);
        Assert.Equal(2, again.DeliveryCount);

        // The second delete succeeded, and the receiver is still serving the queue.
        var later = StorageQueueHarness.NewId();
        await harness.SendAsync(queue, StorageQueueHarness.Envelope(later));
        Assert.Equal(later, StorageQueueHarness.IdOf(await listener.NextAsync()));
    }
}
