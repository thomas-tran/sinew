using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Queues;
using Sinew.Messaging;
using Sinew.Testing.Conformance;

namespace Sinew.Transport.AzureStorageQueues.Tests;

/// <summary>
/// The transport conformance kit (CK-T01 to CK-T05) against Azurite. Waits are real time: the visibility timeout is the broker's
/// clock, so no fake clock can stand in for it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AzureStorageQueuesConformance(AzuriteFixture azurite) : TransportConformanceTests
{
    protected override ValueTask<ITransport> CreateTransportAsync(CancellationToken ct) =>
        new(new AzureStorageQueuesTransport(
            "queues",
            o => new QueueServiceClient(azurite.ConnectionString, o),
            new AzureStorageQueuesOptions
            {
                // CK-T05 leaves a message unsettled; it comes back when this expires, inside the kit's 30 second guard.
                VisibilityTimeout = TimeSpan.FromSeconds(3),
                MinPollInterval = TimeSpan.FromMilliseconds(50),
                MaxPollInterval = TimeSpan.FromMilliseconds(250),
            }));
}
