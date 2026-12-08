using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Publishing;

public class MessagingRegistrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IServiceCollection Services() =>
        new ServiceCollection().AddSingleton<TimeProvider>(new FakeTimeProvider()).AddSinew();

    [Fact]
    public void AddContract_reads_the_wire_name_and_version_from_the_message_attribute()
    {
        using var provider = Services()
            .AddSinewMessaging(m =>
            {
                m.UseInMemoryStore();
                m.UseInMemoryTransport();
                m.AddContract(PublishingJsonContext.Default.OrderShipped, destination: "shipping");
            })
            .BuildServiceProvider(validateScopes: true);

        var registry = provider.GetRequiredService<ContractRegistry>();

        Assert.True(registry.TryResolve(new ContractKey("orders.order-shipped", 2), out var entry));
        Assert.Equal(typeof(OrderShipped), entry.ClrType);
        Assert.Equal("shipping", entry.Destination);
    }

    [Fact]
    public void AddContract_for_a_type_without_the_message_attribute_fails_and_names_the_attribute()
    {
        var failure = Assert.Throws<InvalidOperationException>(() =>
            Services().AddSinewMessaging(m => m.AddContract(PublishingJsonContext.Default.Unnamed, destination: "shipping")));

        Assert.Contains("Unnamed", failure.Message, StringComparison.Ordinal);
        Assert.Contains("[Message", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddContract_twice_for_one_wire_name_and_version_fails()
    {
        Assert.Throws<InvalidOperationException>(() =>
            Services().AddSinewMessaging(m =>
            {
                m.AddContract(PublishingJsonContext.Default.OrderShipped, destination: "shipping");
                m.AddContract(PublishingJsonContext.Default.OrderShipped, destination: "shipping");
            }));
    }

    [Fact]
    public void AddSinewMessaging_without_a_store_fails_and_names_the_options()
    {
        var failure = Assert.Throws<InvalidOperationException>(() =>
            Services().AddSinewMessaging(m => m.UseInMemoryTransport()));

        Assert.Contains("UseInMemoryStore", failure.Message, StringComparison.Ordinal);
        Assert.Contains("UsePostgreSql", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddSinewMessaging_without_a_transport_fails_because_staged_rows_would_never_leave()
    {
        var failure = Assert.Throws<InvalidOperationException>(() =>
            Services().AddSinewMessaging(m => m.UseInMemoryStore()));

        Assert.Contains("transport", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Shards_must_be_at_least_one()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Services().AddSinewMessaging(m => m.Shards = 0));
    }

    [Fact]
    public async Task Shards_apply_to_the_stager_and_the_relay_so_every_shard_is_sent()
    {
        await using var app = OutboxApp.Create(m => m.Shards = 4);
        var sink = await app.ListenAsync("shipping");
        for (var i = 0; i < 12; i++)
        {
            await app.Dispatcher.PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), Ct);
        }

        var result = await app.Relay.RunOnceAsync(Ct);
        var ids = (await sink.NextAsync(12)).Select(CollectingSink.IdOf).ToArray();

        Assert.Equal(4, app.Stager.Shards);
        Assert.Equal(12, result.Sent);
        Assert.Equal(12, ids.Distinct().Count());
    }

    [Fact]
    public async Task AddSinewMessaging_registers_the_relay_and_the_stager_as_singletons_and_the_accessor_per_scope()
    {
        await using var provider = Services()
            .AddSinewMessaging(m =>
            {
                m.UseInMemoryStore();
                m.UseInMemoryTransport();
            })
            .BuildServiceProvider(validateScopes: true);
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();

        Assert.Same(provider.GetRequiredService<OutboxRelay>(), provider.GetRequiredService<OutboxRelay>());
        Assert.Same(provider.GetRequiredService<MessageStager>(), provider.GetRequiredService<MessageStager>());
        Assert.NotSame(first.ServiceProvider.GetRequiredService<StoreTransactionAccessor>(), second.ServiceProvider.GetRequiredService<StoreTransactionAccessor>());
    }
}
