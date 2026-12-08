using System;
using System.Threading.Tasks;
using Azure.Storage.Queues;
using Testcontainers.Azurite;

[assembly: AssemblyFixture(typeof(Sinew.Transport.AzureStorageQueues.Tests.AzuriteFixture))]

namespace Sinew.Transport.AzureStorageQueues.Tests;

/// <summary>
/// One Azurite container (the Microsoft Azure Storage emulator) for the whole test assembly. The image tag is pinned so a new
/// upstream release cannot change test results. Needs a running Docker daemon; run without these tests using
/// <c>--filter-not-trait "Category=Integration"</c>. Azurite is an emulator: timing, throttling and limits of the real service
/// are not exercised.
/// </summary>
public sealed class AzuriteFixture : IAsyncLifetime
{
    /// <summary>The pinned image.</summary>
    public const string Image = "mcr.microsoft.com/azure-storage/azurite:3.38.0";

    // Built inside InitializeAsync, not in a field initializer: Build() already asks Docker for its endpoint, and where Docker cannot
    // be reached (seen on the Windows CI runner) it throws. In a field initializer that throw is in the fixture's constructor and fails
    // every test of the assembly, including the ones that need no container.
    private AzuriteContainer? _container;

    /// <summary>The connection string of the container's storage account.</summary>
    public string ConnectionString => _startFailure is null
        ? _container!.GetConnectionString()
        : throw new InvalidOperationException("The Azurite container did not start, so this integration test cannot run. Start Docker, or run without these tests using --filter-not-trait \"Category=Integration\".", _startFailure);

    private Exception? _startFailure;

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        // A failed start must not fail the whole assembly: the tests that need no container (frames, configuration) still run where
        // Docker cannot run Linux containers, such as the Windows CI runner. Tests that do need it fail with the cause.
        try
        {
            _container = new AzuriteBuilder(Image)
                // The emulator rejects a request whose service API version is newer than it knows. The SDK moves faster than the image.
                .WithCommand("--skipApiVersionCheck")
                .Build();
            await _container.StartAsync();
        }
        catch (Exception e)
        {
            _startFailure = e;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>A queue name no other test uses, so tests share the container without sharing state.</summary>
    /// <returns>A valid, fresh queue name.</returns>
    public static string NewQueueName() => "t-" + Guid.NewGuid().ToString("N");

    /// <summary>A plain queue client without message encoding, to inspect and write raw messages next to the transport.</summary>
    /// <param name="queue">The queue name.</param>
    /// <returns>The client.</returns>
    public QueueClient RawQueue(string queue) => new(ConnectionString, queue);
}
