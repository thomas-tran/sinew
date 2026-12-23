using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Storage.Queues;
using MessagingAot;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Sinew;
using Sinew.Messaging;
using Sinew.Store.PostgreSql;
using Sinew.Transport.AzureStorageQueues;
using Sinew.Transport.InMemory;

// Each check prints one line and the process exits non-zero if any fails. Nothing here needs a database, a broker or a network.
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var failures = new List<string>();

await Check("outbox to in-memory transport to consumer", () => RunPipelineAsync(static m => { m.UseInMemoryStore(); m.UseInMemoryTransport(); }, deadline.Token));
await Check("a contract marked [Encrypted] is encrypted", () => EncryptedContractAsync(deadline.Token));
await Check("a batch handler found by the generator gets a batch", () => HostedBatchAsync(deadline.Token));
await Check("PostgreSQL store reaches the socket", () => PostgreSqlReachesSocketAsync(deadline.Token));
await Check("Storage Queues transport reaches the socket", () => StorageQueuesReachesSocketAsync(deadline.Token));

// The next two checks need a real service, so they run only when CI (or a developer) provides one: a PostgreSQL connection string
// in MESSAGINGAOT_POSTGRES and an Azurite or storage account connection string in MESSAGINGAOT_STORAGE.
var postgres = Environment.GetEnvironmentVariable("MESSAGINGAOT_POSTGRES");
if (string.IsNullOrWhiteSpace(postgres))
{
    Console.WriteLine("skip PostgreSQL store end to end: MESSAGINGAOT_POSTGRES is not set");
}
else
{
    await Check("PostgreSQL store end to end", () => PostgreSqlEndToEndAsync(postgres, deadline.Token));
    await Check("consumer host with the PostgreSQL store", () => PostgreSqlHostedAsync(postgres, deadline.Token));
}

var storage = Environment.GetEnvironmentVariable("MESSAGINGAOT_STORAGE");
if (string.IsNullOrWhiteSpace(storage))
{
    Console.WriteLine("skip Storage Queues end to end: MESSAGINGAOT_STORAGE is not set");
}
else
{
    await Check("Storage Queues transport end to end", () => StorageQueuesEndToEndAsync(storage, deadline.Token));
    await Check("consumer host with the Storage Queues transport", () => StorageQueuesHostedAsync(storage, deadline.Token));
}

if (failures.Count > 0)
{
    Console.Error.WriteLine($"{failures.Count} check(s) failed: {string.Join(", ", failures)}");
    return 1;
}

Console.WriteLine("All checks passed.");
return 0;

async Task Check(string name, Func<Task> body)
{
    try
    {
        await body();
        Console.WriteLine($"ok   {name}");
    }
    catch (Exception ex)
    {
        failures.Add(name);
        Console.Error.WriteLine($"FAIL {name}: {ex}");
    }
}

// Stages an event, lets the relay send it through the transport and lets a consumer handle it once. The store and the transport
// come from the caller; the consumer reads the same store, so its inbox record is written there too.
static async Task RunPipelineAsync(Action<SinewMessagingBuilder> infrastructure, CancellationToken ct, Func<IServiceProvider, Task>? prepare = null)
{
    var reservations = new Reservations();
    await using var provider = new ServiceCollection()
        .AddSingleton(reservations)
        .AddSinewMessaging(messaging =>
        {
            messaging.ServiceName = "aot-smoke";
            infrastructure(messaging);
            messaging.AddContract(ShopJson.Default.OrderPlaced, destination: "orders");
        })
        .BuildServiceProvider(validateScopes: true);
    if (prepare is not null)
    {
        await prepare(provider);
    }

    using var settled = new SemaphoreSlim(0);
    var consumer = new MessageConsumer(
            provider.GetRequiredService<IMessageStore>(),
            provider.GetRequiredService<MessageSerializer>(),
            provider.GetRequiredService<MessageStager>(),
            provider.GetRequiredService<TimeProvider>(),
            new MessageConsumerOptions { Name = "inventory" })
        .Handle<OrderPlaced>((order, _, _) =>
        {
            reservations.Reserve(order);
            return ValueTask.CompletedTask;
        });

    await using var receiver = await provider.GetRequiredService<ITransport>().CreateReceiverAsync(
        new SubscriptionDescriptor { Subscription = "inventory", Source = "orders", MaxInFlight = 2 }, new SettledSink(consumer, settled), ct);
    await receiver.StartAsync(ct);

    using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var relay = provider.GetRequiredService<OutboxRelay>().RunAsync(stopping.Token);

    var store = provider.GetRequiredService<IMessageStore>();
    var stager = provider.GetRequiredService<MessageStager>();
    await using (var transaction = await store.BeginTransactionAsync(ct))
    {
        await stager.StageAsync(transaction, new OrderPlaced(Guid.CreateVersion7(), "SKU-1", 2), ct: ct);
        await transaction.CommitAsync(ct);
    }

    await settled.WaitAsync(ct);
    await stopping.CancelAsync();
    await relay;

    Expect(reservations.Count == 1, $"Expected one reservation, found {reservations.Count}.");
}

// The attribute is read by reflection when the contract is registered. Trimming must not remove it, or the payload would be plaintext.
static async Task EncryptedContractAsync(CancellationToken ct)
{
    await using var provider = new ServiceCollection()
        .AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.UseKeyProvider(new StaticMessageKeyProvider(MessageKey.Generate("aot-smoke")));
            messaging.AddContract(ShopJson.Default.ShipmentRequested, destination: "shipping");
        })
        .BuildServiceProvider(validateScopes: true);
    var serializer = provider.GetRequiredService<MessageSerializer>();
    var message = new ShipmentRequested(Guid.CreateVersion7(), "Alex Example");

    var sent = await serializer.SerializeAsync(message, ct: ct);
    var received = await serializer.DeserializeAsync(sent.Header, sent.Payload, ct);

    Expect(sent.Header.Encryption?.KeyId == "aot-smoke", "The payload was not encrypted.");
    Expect(Equals(message, received.Message), "The encrypted message did not survive the round trip.");
}

// Starts the consumer host (relay and receivers as hosted services), stages an event and waits for the handler it reaches.
static Task RunHostedAsync(Action<SinewMessagingBuilder> infrastructure, CancellationToken ct, Func<IServiceProvider, Task>? prepare = null) =>
    HostAndPublishAsync(
        messaging =>
        {
            infrastructure(messaging);
            messaging.AddContract(ShopJson.Default.OrderReserved, destination: "orders-host");
            messaging.Subscribe("orders-host", "aot-host");
        },
        new OrderReserved(Guid.CreateVersion7(), "SKU-1"),
        ct,
        prepare);

// The same with a batch subscription, in memory.
static Task HostedBatchAsync(CancellationToken ct) =>
    HostAndPublishAsync(
        messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.AddContract(ShopJson.Default.StockCounted, destination: "stock");
            messaging.SubscribeBatch<StockCounted>("stock", "aot-batch", batch => batch.MaxSize = 1);
        },
        new StockCounted("SKU-1", 3),
        ct);

static async Task HostAndPublishAsync<T>(Action<SinewMessagingBuilder> configure, T message, CancellationToken ct, Func<IServiceProvider, Task>? prepare = null)
    where T : class
{
    var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
    builder.Services.AddSingleton<HostedSignal>();
    builder.Services.AddSinew().AddMessagingAotModule();
    builder.Services.AddSinewMessaging(messaging =>
    {
        messaging.ServiceName = "aot-host";
        configure(messaging);
        messaging.UseHost();
    });

    using var host = builder.Build();
    if (prepare is not null)
    {
        await prepare(host.Services);
    }

    await host.StartAsync(ct);
    try
    {
        await using (var transaction = await host.Services.GetRequiredService<IMessageStore>().BeginTransactionAsync(ct))
        {
            await host.Services.GetRequiredService<MessageStager>().StageAsync(transaction, message, ct: ct);
            await transaction.CommitAsync(ct);
        }

        await host.Services.GetRequiredService<HostedSignal>().Handled.WaitAsync(ct);
    }
    finally
    {
        await host.StopAsync(CancellationToken.None);
    }
}

static async Task PostgreSqlHostedAsync(string connectionString, CancellationToken ct)
{
    await using var dataSource = NpgsqlDataSource.Create(connectionString);
    await RunHostedAsync(
        messaging =>
        {
            messaging.UsePostgreSql(dataSource);
            messaging.UseInMemoryTransport();
        },
        ct,
        services => PostgreSqlSchema.EnsureAsync(dataSource, PostgreSqlSchema.DefaultSchema, services.GetRequiredService<TimeProvider>(), ct));
}

static Task StorageQueuesHostedAsync(string connectionString, CancellationToken ct) =>
    RunHostedAsync(
        messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseAzureStorageQueues(connectionString, queues => queues.QueueNamePrefix = "aotsmoke-");
        },
        ct);

static async Task PostgreSqlEndToEndAsync(string connectionString, CancellationToken ct)
{
    await using var dataSource = NpgsqlDataSource.Create(connectionString);
    await RunPipelineAsync(
        messaging =>
        {
            messaging.UsePostgreSql(dataSource);
            messaging.UseInMemoryTransport();
        },
        ct,
        provider => PostgreSqlSchema.EnsureAsync(dataSource, PostgreSqlSchema.DefaultSchema, provider.GetRequiredService<TimeProvider>(), ct));
}

static Task StorageQueuesEndToEndAsync(string connectionString, CancellationToken ct) =>
    RunPipelineAsync(
        messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseAzureStorageQueues(connectionString, queues => queues.QueueNamePrefix = "aotsmoke-");
        },
        ct);

// A data source that points at a closed port. The store must get as far as opening the socket: a missing constructor, a
// reflection-based path or any other trimming failure in Npgsql or the store throws something else before it gets there.
static async Task PostgreSqlReachesSocketAsync(CancellationToken ct)
{
    await using var dataSource = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Username=smoke;Password=smoke;Database=smoke;Timeout=5;Pooling=false");
    await using var provider = new ServiceCollection()
        .AddSinewMessaging(messaging =>
        {
            messaging.UsePostgreSql(dataSource);
            messaging.UseInMemoryTransport();
            messaging.AddContract(ShopJson.Default.OrderPlaced, destination: "orders");
        })
        .BuildServiceProvider(validateScopes: true);

    Expect(provider.GetRequiredService<IMessageStore>() is PostgreSqlMessageStore, "The PostgreSQL store was not registered.");
    var failure = await Capture(async () => await provider.GetRequiredService<IMessageStore>().BeginTransactionAsync(ct));
    ExpectConnectionFailure(failure);
}

// A queue endpoint on a closed port, with retries off so the failure is immediate. The transport creates the queue before it sends.
static async Task StorageQueuesReachesSocketAsync(CancellationToken ct)
{
    await using var provider = new ServiceCollection()
        .AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseAzureStorageQueues(
                static (_, options) =>
                {
                    options.Retry.MaxRetries = 0;
                    options.Retry.NetworkTimeout = TimeSpan.FromSeconds(5);
                    options.Retry.Mode = RetryMode.Fixed;
                    return new QueueServiceClient("DefaultEndpointsProtocol=http;AccountName=smoke;AccountKey=c21va2U=;QueueEndpoint=http://127.0.0.1:1/smoke;", options);
                });
            messaging.AddContract(ShopJson.Default.OrderPlaced, destination: "orders");
        })
        .BuildServiceProvider(validateScopes: true);

    var transport = provider.GetRequiredService<AzureStorageQueuesTransport>();
    var failure = await Capture(async () => await transport.CreateSenderAsync(new SenderDescriptor { Route = "orders", Destination = "orders" }, ct));
    ExpectConnectionFailure(failure);
}

static async Task<Exception?> Capture(Func<Task> action)
{
    try
    {
        await action();
        return null;
    }
    catch (Exception ex)
    {
        return ex;
    }
}

// A connection failure is the expected result. Anything else (NotSupportedException, MissingMethodException, TypeInitializationException)
// is how a trimmed or Native AOT binary fails when code it needs was removed or cannot be generated.
static void ExpectConnectionFailure(Exception? failure)
{
    Expect(failure is not null, "The call succeeded, but nothing is listening on the port it was pointed at.");
    for (var current = failure; current is not null; current = current.InnerException)
    {
        if (current is SocketException)
        {
            return;
        }
    }

    throw new InvalidOperationException("Expected a socket failure from a closed port.", failure);
}

static void Expect(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}
