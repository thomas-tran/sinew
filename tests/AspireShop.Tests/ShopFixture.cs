using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;
using AspireShop.Inventory;
using AspireShop.Notifications;
using AspireShop.OrderApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.Azurite;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(AspireShop.Tests.ShopFixture))]

namespace AspireShop.Tests;

/// <summary>
/// One PostgreSQL and one Azurite container (pinned images) and the three services, started once for the assembly. The services run
/// in this process on loopback ports chosen by the operating system. Needs a Docker daemon that runs Linux containers; where it
/// is missing the tests are skipped, not failed.
/// </summary>
public sealed class ShopFixture : IAsyncLifetime
{
    public const string SagaTimeout = "00:00:20";

    // Built in InitializeAsync, not here: building a container asks Docker, and a constructor that throws fails every test of the assembly,
    // including those that need no container, instead of skipping the ones that do.
    private PostgreSqlContainer? _postgres;
    private AzuriteContainer? _azurite;

    private readonly List<WebApplication> _apps = [];

    public HttpClient OrderApi { get; private set; } = null!;

    public HttpClient Inventory { get; private set; } = null!;

    public HttpClient Notifications { get; private set; } = null!;

    public string OrdersConnectionString { get; private set; } = "";

    /// <summary>Why the containers or services did not start, or null when they did.</summary>
    public Exception? StartFailure { get; private set; }

    public async ValueTask InitializeAsync()
    {
        try
        {
            _postgres = new PostgreSqlBuilder("postgres:17.6-alpine").Build();

            // Azurite's well-known development account is fine for a container that lives for one test run and is reachable only on loopback.
            _azurite = new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:3.38.0")
                .WithCommand("--skipApiVersionCheck", "--inMemoryPersistence")
                .Build();
            await _postgres.StartAsync();
            await _azurite.StartAsync();

            // One database per service, as in the AppHost.
            await using (var admin = new NpgsqlConnection(_postgres.GetConnectionString()))
            {
                await admin.OpenAsync();
                foreach (var name in new[] { "ordersdb", "inventorydb", "notificationsdb" })
                {
                    await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
                    await create.ExecuteNonQueryAsync();
                }
            }

            string Database(string name) => new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = name }.ConnectionString;
            OrdersConnectionString = Database("ordersdb");
            var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

            string[] Settings(string database) =>
            [
                "--environment=Development",
                "--urls=http://127.0.0.1:0",
                $"--ConnectionStrings:{database}={Database(database)}",
                $"--ConnectionStrings:queues={_azurite.GetConnectionString()}",
                "--Sinew:Encryption:CurrentKeyId=dev",
                $"--Sinew:Encryption:Keys:dev={key}",
                $"--Shop:Saga:OrderTimeout={SagaTimeout}",
                // Short, so the retention test does not wait minutes.
                "--Shop:Retention:SentOutbox=00:00:05",
                "--Shop:Retention:Interval=00:00:02",
            ];

            Inventory = await StartAsync(InventoryApp.Build(Settings("inventorydb")));
            Notifications = await StartAsync(NotificationsApp.Build(Settings("notificationsdb")));
            OrderApi = await StartAsync(OrderApiApp.Build(Settings("ordersdb")));
        }
        catch (Exception e)
        {
            StartFailure = e;
        }
    }

    private async Task<HttpClient> StartAsync(WebApplication app)
    {
        _apps.Add(app);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new HttpClient { BaseAddress = new Uri(address) };
    }

    public async ValueTask DisposeAsync()
    {
        OrderApi?.Dispose();
        Inventory?.Dispose();
        Notifications?.Dispose();
        foreach (var app in _apps)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }

        if (_azurite is not null)
        {
            await _azurite.DisposeAsync();
        }

        if (_postgres is not null)
        {
            await _postgres.DisposeAsync();
        }
    }
}
