using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.Store.CosmosDb.Tests;

public sealed class CosmosRegistrationTests(CosmosEmulatorFixture emulator)
{
    private static readonly Uri Account = new("https://account.documents.azure.com:443/");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("http://account.documents.azure.com")]
    [InlineData("account.documents.azure.com")]
    [InlineData("https://user:topsecret@account.documents.azure.com")]
    [InlineData("https://account.documents.azure.com/?AccountKey=topsecret")]
    [InlineData("https://account.documents.azure.com/;AccountKey=topsecret;")]
    [InlineData("https://account.documents.azure.com/#topsecret")]
    public void An_endpoint_that_is_not_a_plain_https_account_is_refused_without_repeating_it(string endpoint)
    {
        var ex = Assert.Throws<ArgumentException>(() => Register(m => m.UseCosmosDb(new Uri(endpoint, UriKind.RelativeOrAbsolute), "shop", "messaging")));

        Assert.DoesNotContain("topsecret", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_endpoint_overload_registers_the_store_and_its_startup_check_and_opens_no_connection()
    {
        using var provider = Register(m => m.UseCosmosDb(Account, "shop", "messaging")).BuildServiceProvider();

        var store = provider.GetRequiredService<IMessageStore>();

        Assert.Same(provider.GetRequiredService<CosmosDbMessageStore>(), store);
        Assert.Single(provider.GetServices<IHostedService>().OfType<CosmosDbStartupCheck>());
        Assert.Null(provider.GetService<CosmosClient>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("pk")]
    [InlineData("/")]
    [InlineData("/a/b")]
    [InlineData("/id")]
    [InlineData("/tenant")]
    [InlineData("/ttl")]
    [InlineData("/_etag")]
    public void A_partition_key_path_the_store_cannot_use_is_refused_at_registration(string path) =>
        Assert.Throws<ArgumentException>(() => Register(m => m.UseCosmosDb(Account, "shop", "messaging", configure: o => o.PartitionKeyPath = path)));

    [Fact]
    public void An_empty_partition_or_an_unusable_lock_duration_is_refused_at_registration()
    {
        Assert.Throws<ArgumentException>(() => Register(m => m.UseCosmosDb(Account, "shop", "messaging", configure: o => o.Partition = "")));
        Assert.Throws<ArgumentException>(() => Register(m => m.UseCosmosDb(Account, "shop", "messaging", configure: o => o.LockDuration = TimeSpan.Zero)));
        Assert.Throws<ArgumentException>(() => Register(m => m.UseCosmosDb(Account, "shop", "messaging", configure: o => o.LockDuration = TimeSpan.FromDays(2))));
    }

    [Fact]
    public void The_store_and_its_transaction_have_no_public_constructor()
    {
        Assert.Empty(typeof(CosmosDbMessageStore).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(CosmosDbStoreTransaction).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
    }

    [Theory]
    [InlineData(ConsistencyLevel.Eventual, 1)]
    [InlineData(ConsistencyLevel.ConsistentPrefix, 1)]
    [InlineData(ConsistencyLevel.Session, 2)]
    [InlineData(ConsistencyLevel.BoundedStaleness, 2)]
    public void An_account_with_weak_consistency_or_several_write_regions_is_refused(ConsistencyLevel consistency, int writeRegions) =>
        Assert.Throws<InvalidOperationException>(() => CosmosDbStartupCheck.RequireAccount(consistency, writeRegions));

    [Theory]
    [InlineData(ConsistencyLevel.Session)]
    [InlineData(ConsistencyLevel.BoundedStaleness)]
    [InlineData(ConsistencyLevel.Strong)]
    public void An_account_with_session_consistency_or_stronger_and_one_write_region_is_accepted(ConsistencyLevel consistency) =>
        CosmosDbStartupCheck.RequireAccount(consistency, 1);

    [Fact]
    public void An_endpoint_without_TLS_is_refused_at_startup() =>
        Assert.Throws<InvalidOperationException>(() => CosmosDbStartupCheck.RequireEncryption(new Uri("http://localhost:8081")));

    [Fact]
    public void A_container_that_deletes_or_does_not_index_documents_is_refused()
    {
        var options = new CosmosDbStoreOptions();
        var expiring = CosmosDbSchema.DefineContainer("messaging");
        expiring.DefaultTimeToLive = 3600;
        var unindexed = CosmosDbSchema.DefineContainer("messaging");
        unindexed.IndexingPolicy.IndexingMode = IndexingMode.None;

        Assert.Contains("time to live", Assert.Throws<InvalidOperationException>(() => CosmosDbStartupCheck.RequireSettings(expiring, options)).Message, StringComparison.Ordinal);
        Assert.Contains("indexing mode", Assert.Throws<InvalidOperationException>(() => CosmosDbStartupCheck.RequireSettings(unindexed, options)).Message, StringComparison.Ordinal);
        expiring.DefaultTimeToLive = null;
        Assert.Throws<InvalidOperationException>(() => CosmosDbStartupCheck.RequireSettings(expiring, options));
        CosmosDbStartupCheck.RequireSettings(CosmosDbSchema.DefineContainer("messaging"), options);
    }

    [Fact]
    public void Document_ids_keep_case_and_parts_apart_and_hold_no_character_Cosmos_DB_refuses()
    {
        string[] ids =
        [
            DocumentId.Outbox(null, "order-1"), DocumentId.Outbox(null, "ORDER-1"), DocumentId.Outbox("a", "bc"), DocumentId.Outbox("ab", "c"),
            DocumentId.Outbox("", "a/b\\c?d#e"), DocumentId.Inbox("a", "bc", "d"), DocumentId.Inbox("ab", "c", "d"), DocumentId.Outbox(null, new string('x', 5000)),
        ];

        Assert.Equal(ids.Length, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(DocumentId.Outbox("", "order-1"), ids[0]);
        Assert.All(ids, id =>
        {
            Assert.True(id.Length < 255);
            Assert.All(id, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        });
    }

    [Fact]
    public void A_document_carries_the_partition_key_property_even_when_its_value_needs_escaping()
    {
        using var client = new CosmosClient("https://localhost:8081", Convert.ToBase64String(new byte[64]));
        var partition = new CosmosPartition(client.GetContainer("d", "c"), new CosmosDbStoreOptions { Partition = "a\"b\\é", PartitionKeyPath = "/region" });

        using var json = JsonDocument.Parse(partition.Serialize(new SequenceDocument { Id = DocumentId.Sequence, Value = 7 }));

        Assert.Equal("a\"b\\é", json.RootElement.GetProperty("region").GetString());
        Assert.Equal(7, json.RootElement.GetProperty("value").GetInt64());
        Assert.False(json.RootElement.TryGetProperty("_etag", out _));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task A_missing_container_stops_the_host_from_starting_and_is_not_created()
    {
        var name = "missing-" + Guid.NewGuid().ToString("N");
        using var provider = Register(m => m.UseCosmosDb(_ => emulator.Client, emulator.Database.Id, name)).BuildServiceProvider();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetServices<IHostedService>().OfType<CosmosDbStartupCheck>().Single().StartAsync(Ct));

        Assert.Contains(name, ex.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<CosmosException>(() => emulator.Database.GetContainer(name).ReadContainerAsync(cancellationToken: Ct));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task A_container_with_another_partition_key_path_stops_the_host_from_starting()
    {
        var name = "other-" + Guid.NewGuid().ToString("N");
        await emulator.Database.CreateContainerAsync(new ContainerProperties(name, "/region"), cancellationToken: Ct);
        using var provider = Register(m => m.UseCosmosDb(_ => emulator.Client, emulator.Database.Id, name)).BuildServiceProvider();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetServices<IHostedService>().OfType<CosmosDbStartupCheck>().Single().StartAsync(Ct));

        Assert.Contains("/region", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task A_container_with_a_partition_key_path_of_its_own_works_when_the_option_names_it()
    {
        var name = "region-" + Guid.NewGuid().ToString("N");
        var options = new CosmosDbStoreOptions { PartitionKeyPath = "/region", Partition = "eu" };
        await CosmosDbSchema.CreateIfNotExistsAsync(emulator.Database, name, options, ct: Ct);
        using var provider = Register(m => m.UseCosmosDb(_ => emulator.Client, emulator.Database.Id, name, o => (o.PartitionKeyPath, o.Partition) = ("/region", "eu"))).BuildServiceProvider();
        await provider.GetServices<IHostedService>().OfType<CosmosDbStartupCheck>().Single().StartAsync(Ct);

        await using var tx = await provider.GetRequiredService<IMessageStore>().BeginTransactionAsync(Ct);

        Assert.Equal(InboxOutcome.Recorded, await tx.RecordInboxAsync(new InboxEntry(null, "inventory", "m-1", new byte[] { 1 }), Ct));
        await tx.CommitAsync(Ct);
    }

    private static ServiceCollection Register(Action<SinewMessagingBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddSinewMessaging(m =>
        {
            m.UseInMemoryTransport();
            configure(m);
        });
        return services;
    }
}
