using System;
using System.Threading.Tasks;
using Azure.Storage.Blobs;
using Testcontainers.Azurite;

[assembly: AssemblyFixture(typeof(Sinew.ClaimCheck.AzureBlob.Tests.AzuriteFixture))]

namespace Sinew.ClaimCheck.AzureBlob.Tests;

/// <summary>One Azurite container for the test assembly. An emulator: throttling, latency, roles and lifecycle rules of the service are not exercised.</summary>
public sealed class AzuriteFixture : IAsyncLifetime
{
    private AzuriteContainer? _container;
    private Exception? _startFailure;

    public async ValueTask InitializeAsync()
    {
        // Deferred, so the tests that need no container still run where Docker cannot run Linux containers.
        try
        {
            _container = new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:3.38.0")
                .WithCommand("--skipApiVersionCheck")
                .Build();
            await _container.StartAsync();
        }
        catch (Exception e)
        {
            _startFailure = e;
        }
    }

    public ValueTask DisposeAsync() => _container?.DisposeAsync() ?? default;

    /// <summary>A client of a container no other test uses. The container does not exist yet.</summary>
    public BlobContainerClient NewContainer() => _startFailure is null
        ? new BlobContainerClient(_container!.GetConnectionString(), "c-" + Guid.NewGuid().ToString("N"))
        : throw new InvalidOperationException("The Azurite container did not start, so this integration test cannot run. Start Docker, or run without these tests using --filter-not-trait \"Category=Integration\".", _startFailure);
}
