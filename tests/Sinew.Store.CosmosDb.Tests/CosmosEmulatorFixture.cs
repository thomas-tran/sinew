using System;
using System.Net.Http;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using Microsoft.Azure.Cosmos;
using Testcontainers.CosmosDb;

[assembly: AssemblyFixture(typeof(Sinew.Store.CosmosDb.Tests.CosmosEmulatorFixture))]

namespace Sinew.Store.CosmosDb.Tests;

/// <summary>
/// One container of the Azure Cosmos DB emulator for the whole test assembly, with its telemetry switched off. The image tag is pinned
/// so a new upstream release cannot change test results. Needs a running Docker daemon; run without these tests using
/// <c>--filter-not-trait "Category=Integration"</c>. It is an emulator: it checks no roles, charges no request units, never throttles
/// and has one replica, so consistency between replicas is not exercised.
/// </summary>
public sealed class CosmosEmulatorFixture : IAsyncLifetime
{
    /// <summary>The pinned image.</summary>
    public const string Image = "mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator:vnext-EN20261123";

    private const string DatabaseId = "sinew-tests";
    private const int HealthPort = 8080;

    // The key every copy of the emulator ships with. It is published in Microsoft's documentation and opens no Azure account.
    private const string EmulatorKey = "C2y6yDjf5/R+ob0N8A7Cgv30VRDJIWEHLM+4QDU5DE2nQ9nDuVTqobD4b8mGGyPMbIZnqyMsEcaGQy67XIw/Jw==";

    private CosmosDbContainer? _container;
    private CosmosClient? _client;
    private Exception? _startFailure;

    /// <summary>A client of the emulator that all tests share.</summary>
    public CosmosClient Client => _client
        ?? throw new InvalidOperationException("The Cosmos DB emulator did not start, so this integration test cannot run. Start Docker, or run without these tests using --filter-not-trait \"Category=Integration\".", _startFailure);

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        // A failed start must not fail the whole assembly: the tests that need no container still run where Docker cannot run Linux
        // containers, such as the Windows CI runner. Tests that do need it fail with the cause.
        try
        {
            _container = new CosmosDbBuilder(Image)
                .WithEnvironment("PROTOCOL", "https")
                .WithEnvironment("ENABLE_TELEMETRY", "false")
                .WithPortBinding(HealthPort, assignRandomHostPort: true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(HealthPort).ForPath("/ready")))
                .Build();
            await _container.StartAsync();
            _client = CreateClient();
            await _client.CreateDatabaseIfNotExistsAsync(DatabaseId);
        }
        catch (Exception e)
        {
            _client = null;
            _startFailure = e;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>A client with its own connections and session, like another process would have.</summary>
    /// <param name="fault">Sees every HTTP request of the client, or <see langword="null"/>.</param>
    /// <returns>The client.</returns>
    public CosmosClient CreateClient(FaultHandler? fault = null)
    {
        var endpoint = new UriBuilder(Uri.UriSchemeHttps, _container!.Hostname, _container.GetMappedPublicPort(CosmosDbBuilder.CosmosDbPort)).Uri;
        return new CosmosClient(endpoint.ToString(), EmulatorKey, new CosmosClientOptions
        {
            ConnectionMode = ConnectionMode.Gateway,
            LimitToEndpoint = true,
            HttpClientFactory = () =>
            {
                HttpMessageHandler inner = new HttpClientHandler
                {
                    // The emulator signs its own certificate. This callback exists in the tests only.
                    ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
                };
                if (fault is not null)
                {
                    fault.InnerHandler = inner;
                    inner = fault;
                }

                return new HttpClient(inner);
            },
        });
    }

    /// <summary>The database all tests share.</summary>
    public Database Database => Client.GetDatabase(DatabaseId);
}
