using System;
using System.Security.Cryptography;
using Aspire.Hosting;
using AspireShop.AppHost;
using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);

// #region apphost-infrastructure
// One PostgreSQL server, one database per service: the services share a server, not tables. No data volume, so every run starts empty.
var postgres = builder.AddPostgres("postgres").WithImageTag("17.6-alpine");
var ordersDb = postgres.AddDatabase("ordersdb");
var inventoryDb = postgres.AddDatabase("inventorydb");
var notificationsDb = postgres.AddDatabase("notificationsdb");

// Azure Storage Queues through Azurite. Azure Service Bus is not run here: see the README.
var azurite = AzuriteResource.Add(builder, "azurite");

// A random 256-bit message key for every run, given to every service under the names ConfigurationMessageKeyProvider reads.
// It is for development only: it is never written to a file, and it is lost when the AppHost stops.
var messageKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
// #endregion apphost-infrastructure

// #region apphost-services
var inventory = builder.AddProject<Projects.AspireShop_Inventory>("inventory")
    .WithReference(inventoryDb).WaitFor(inventoryDb)
    .WaitFor(azurite.Container)
    .WithHttpHealthCheck("/health");

var notifications = builder.AddProject<Projects.AspireShop_Notifications>("notifications")
    .WithReference(notificationsDb).WaitFor(notificationsDb)
    .WaitFor(azurite.Container)
    .WithHttpHealthCheck("/health");

var orderApi = builder.AddProject<Projects.AspireShop_OrderApi>("order-api")
    .WithReference(ordersDb).WaitFor(ordersDb)
    .WaitFor(azurite.Container)
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints();

// The same storage account and message key for every service. The settings below, when given to the AppHost (for example
// --Shop:Saga:OrderTimeout=00:00:20), are passed on, so a run can shorten the saga timeout.
string[] ForwardedSettings = ["Shop:Saga:OrderTimeout", "Shop:Notifications:FeedbackDelay", "Shop:Retention:SentOutbox", "Shop:Retention:Interval"];
foreach (var service in new[] { inventory, notifications, orderApi })
{
    service.WithEnvironment("ConnectionStrings__queues", azurite.ConnectionString)
        .WithEnvironment("Sinew__Encryption__CurrentKeyId", "dev")
        .WithEnvironment("Sinew__Encryption__Keys__dev", messageKey);

    foreach (var setting in ForwardedSettings)
    {
        if (builder.Configuration[setting] is { } value)
        {
            service.WithEnvironment(setting.Replace(":", "__", StringComparison.Ordinal), value);
        }
    }
}
// #endregion apphost-services

builder.Build().Run();
