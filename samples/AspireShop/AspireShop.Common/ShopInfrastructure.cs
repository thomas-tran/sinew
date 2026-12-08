using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Queues;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Sinew.Messaging;
using Sinew.Messaging.KeyVault;
using Sinew.Store.PostgreSql;
using Sinew.Transport.AzureStorageQueues;

namespace AspireShop.Common;

/// <summary>What identifies one service to the shared wiring.</summary>
/// <param name="Name">The service name. It is the producer in every envelope and the name in traces.</param>
/// <param name="Database">The connection string name of the service's own database. The AppHost passes it as <c>ConnectionStrings__{Database}</c>.</param>
/// <param name="Schema">The schema that holds the Sinew tables and the service's own tables.</param>
/// <param name="CreateTables">SQL that creates the service's own tables if they are missing. Runs after the Sinew schema exists.</param>
public sealed record ShopService(string Name, string Database, string Schema, string CreateTables);

public static partial class ShopInfrastructure
{
    /// <summary>The connection string name of the storage account. The AppHost passes it as <c>ConnectionStrings__queues</c>.</summary>
    public const string QueuesConnectionName = "queues";

    /// <summary>In front of every destination to form the queue name, so the shop's queues are recognisable in a shared account.</summary>
    public const string QueueNamePrefix = "shop-";

    // #region add-shop-messaging
    /// <summary>
    /// Wires a service to its PostgreSQL database and the storage queues, runs the consumer host (relay, receivers, maintenance and
    /// retention), and registers the Sinew health checks. <paramref name="configure"/> adds what is specific to the service:
    /// its contracts and subscriptions.
    /// </summary>
    public static void AddShopMessaging(this IHostApplicationBuilder builder, ShopService service, Action<SinewMessagingBuilder> configure)
    {
        var database = builder.Configuration.GetConnectionString(service.Database)
            ?? throw new InvalidOperationException($"The connection string '{service.Database}' is not set. Run the service from the AppHost, or set ConnectionStrings__{service.Database}.");
        var storage = builder.Configuration.GetConnectionString(QueuesConnectionName)
            ?? throw new InvalidOperationException($"The connection string '{QueuesConnectionName}' is not set. Run the service from the AppHost, or set ConnectionStrings__{QueuesConnectionName} to a storage account or Azurite.");

        // The container disposes a data source it creates, so the pool is closed when the host stops.
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(database));

        // Registered before AddSinewMessaging: hosted services start in registration order, and the relay and receivers must find their tables.
        builder.Services.AddHostedService(sp => new ShopInitializer(
            sp.GetRequiredService<NpgsqlDataSource>(), storage, service, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<ShopInitializer>>()));

        builder.Services.AddSinewMessaging(messaging =>
        {
            messaging.ServiceName = service.Name;
            messaging.UsePostgreSql(sp => sp.GetRequiredService<NpgsqlDataSource>(), store => store.Schema = service.Schema);

            // Azure Storage Queues through the connection string the AppHost built. Service Bus is chosen here and nowhere else:
            // see the Service Bus section of the sample's README for the same wiring against a namespace.
            messaging.UseAzureStorageQueues(storage, queues => queues.QueueNamePrefix = QueueNamePrefix);
            UseKeys(messaging, builder.Configuration);
            configure(messaging);

            messaging.UseHost();
            messaging.UseRetention(retention => ConfigureRetention(retention, builder.Configuration));
        });

        builder.Services.AddHealthChecks()
            .AddCheck<OutboxRelayHealthCheck>("outbox-relay")
            .AddCheck<MessageStoreHealthCheck>("message-store")
            .AddCheck<ReceiversHealthCheck>("receivers");
    }
    // #endregion add-shop-messaging

    // #region message-keys
    private static void UseKeys(SinewMessagingBuilder messaging, IConfiguration configuration)
    {
        var keys = configuration.GetSection("Sinew:Encryption");

        // Key Vault is chosen by configuration only. The keys in the section are then wrapped values that only Key Vault can open.
        // That path was never run against a real vault; see the README.
        if (configuration["Shop:KeyVault:KeyId"] is { Length: > 0 } keyEncryptionKey)
        {
            messaging.UseKeyVaultKeyProvider(new Uri(keyEncryptionKey), keys);
            return;
        }

        // Development: the AppHost generates a random 256-bit key at every start and gives the same one to every service as
        // Sinew__Encryption__Keys__dev, with Sinew__Encryption__CurrentKeyId=dev. Nothing is stored, so a restart of the AppHost
        // makes messages still in a queue unreadable; that is acceptable for a sample and not for a service.
        messaging.UseKeyProvider(new ConfigurationMessageKeyProvider(keys));
    }
    // #endregion message-keys

    /// <summary>How long the inbox recognises a duplicate: <c>Shop:Retention:Inbox</c>, 14 days by default. The saga tombstone uses it too.</summary>
    public static TimeSpan InboxWindow(IConfiguration configuration) =>
        configuration.GetValue("Shop:Retention:Inbox", TimeSpan.FromDays(14));

    // #region retention-settings
    private static void ConfigureRetention(RetentionOptions retention, IConfiguration configuration)
    {
        var section = configuration.GetSection("Shop:Retention");
        // Ages are measured on the store's clock. The inbox window must outlast the longest redelivery the queue can make; Storage
        // Queues messages here never expire, so the window is a trade-off between table size and how late a duplicate may arrive.
        retention.SentOutbox = section.GetValue("SentOutbox", TimeSpan.FromDays(7));
        retention.Inbox = InboxWindow(configuration);
        retention.ResolvedQuarantine = section.GetValue("ResolvedQuarantine", TimeSpan.FromDays(90));
        retention.Interval = section.GetValue("Interval", TimeSpan.FromMinutes(5));
    }
    // #endregion retention-settings

    /// <summary>Creates the Sinew tables and the service's own tables, and waits for PostgreSQL and the storage account to answer.</summary>
    private sealed partial class ShopInitializer(NpgsqlDataSource database, string storage, ShopService service, TimeProvider time, ILogger<ShopInitializer> logger) : IHostedService
    {
        private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            // The AppHost starts the containers and the services together. A container that is "running" may not accept connections yet,
            // so a dependency that is not ready is retried here instead of failing the host on the first attempt.
            await RetryAsync("PostgreSQL", EnsureDatabaseAsync, cancellationToken);
            await RetryAsync("Azure Storage", EnsureStorageAsync, cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        private async Task EnsureDatabaseAsync(CancellationToken ct)
        {
            await PostgreSqlSchema.EnsureAsync(database, service.Schema, time, ct);
            await using var command = database.CreateCommand(service.CreateTables);
            await command.ExecuteNonQueryAsync(ct);
        }

        private async Task EnsureStorageAsync(CancellationToken ct)
        {
            var queues = new QueueServiceClient(storage);
            await foreach (var _ in queues.GetQueuesAsync(cancellationToken: ct).WithCancellation(ct))
            {
                break;
            }
        }

        [LoggerMessage(Level = LogLevel.Warning, Message = "{Dependency} is not ready for {Service} yet ({Failure}). Retrying.")]
        private partial void LogNotReady(string dependency, string service, string failure);

        private async Task RetryAsync(string dependency, Func<CancellationToken, Task> attempt, CancellationToken ct)
        {
            var deadline = time.GetUtcNow() + Patience;
            while (true)
            {
                try
                {
                    await attempt(ct);
                    return;
                }
                catch (Exception failure) when (failure is not OperationCanceledException && time.GetUtcNow() < deadline)
                {
                    LogNotReady(dependency, service.Name, failure.GetType().Name);
                    await Task.Delay(TimeSpan.FromSeconds(1), time, ct);
                }
            }
        }
    }
}
