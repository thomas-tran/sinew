using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew.Messaging;

namespace Sinew.Transport.AzureEventHubs.Tests;

/// <summary>Configuration the adapter cannot honour fails when the transport is built or a sender or receiver is created, which is startup.</summary>
public sealed class TransportConfigurationTests
{
    private static readonly Uri Container = new("https://account.blob.core.windows.net/checkpoints");
    private const string EmulatorConnection = "Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";
    private const string RealConnection = "Endpoint=sb://contoso.servicebus.windows.net;SharedAccessKeyName=root;SharedAccessKey=top-secret";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void A_receive_ends_soon_because_the_client_waits_for_the_rest_of_it_after_a_lost_connection()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), EventHubsConnector.ProcessorOptions(new AzureEventHubsOptions()).MaximumWaitTime);
    }

    [Fact]
    public async Task Capabilities_declare_what_event_hubs_does()
    {
        await using var harness = new EventHubsHarness(o => o.MaxUnsettledEvents = 100);

        Assert.Equal(
            new TransportCapabilities(
                SettlementModel.Offset, OrderingModel.PartitionKey, NativeDeduplication: false, DeduplicationWindow: null, NativeDelayedDelivery: false, MaxDelay: null,
                NativeDeadLetter: false, LeaseRenewal: false, MaxMessageBytes: 1024 * 1024, BrokerSideFiltering: false, PerKeyOrderingAcrossConsumers: true) { MaxBatchSize = 100 },
            harness.Transport.Capabilities);
    }

    [Fact]
    public async Task A_route_with_a_topic_template_is_refused()
    {
        await using var harness = new EventHubsHarness();

        await Assert.ThrowsAsync<NotSupportedException>(async () => await harness.Transport.CreateSenderAsync(
            new SenderDescriptor { Route = "orders", Destination = "orders", TopicTemplate = "orders.{region}" }, Ct));
    }

    [Fact]
    public async Task A_subscription_with_topic_patterns_is_refused_because_the_service_does_not_filter()
    {
        await using var harness = new EventHubsHarness();

        await Assert.ThrowsAsync<NotSupportedException>(() => ReceiveAsync(harness, new SubscriptionDescriptor { Subscription = "billing", Source = "orders", TopicPatterns = ["orders.*"] }));
    }

    [Theory]
    [InlineData(ConsumerMode.Competing, true)]
    [InlineData(ConsumerMode.ConsumerGroup, true)]
    [InlineData(ConsumerMode.ShareGroup, false)]
    [InlineData(ConsumerMode.Broadcast, false)]
    public async Task Only_modes_that_a_consumer_group_gives_are_accepted(ConsumerMode mode, bool accepted)
    {
        await using var harness = new EventHubsHarness();
        var subscription = new SubscriptionDescriptor { Subscription = "billing", Source = "orders", Mode = mode };

        if (accepted)
        {
            await ReceiveAsync(harness, subscription);
        }
        else
        {
            var error = await Assert.ThrowsAsync<NotSupportedException>(() => ReceiveAsync(harness, subscription));
            Assert.Contains(mode.ToString(), error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_receiver_needs_at_least_one_message_in_flight()
    {
        await using var harness = new EventHubsHarness();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ReceiveAsync(harness, new SubscriptionDescriptor { Subscription = "billing", Source = "orders", MaxInFlight = 0 }));
    }

    [Fact]
    public async Task Two_consumers_cannot_read_through_one_consumer_group()
    {
        await using var harness = new EventHubsHarness(o => o.ConsumerGroup("orders", "shipping", "BILLING"));
        harness.Namespace.Hub("orders").ConsumerGroups.Add("BILLING");
        var billing = new SubscriptionDescriptor { Subscription = "billing", Source = "orders" };
        await ReceiveAsync(harness, billing);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ReceiveAsync(harness, new SubscriptionDescriptor { Subscription = "shipping", Source = "orders" }));

        Assert.Contains("billing", error.Message, StringComparison.Ordinal);
        Assert.Contains("shipping", error.Message, StringComparison.Ordinal);
        await ReceiveAsync(harness, billing);
    }

    [Theory]
    [InlineData("CheckpointInterval")]
    [InlineData("MaxUnsettledEvents")]
    [InlineData("HandlerFailureDelay")]
    [InlineData("MaxMessageBytes")]
    [InlineData("PrefetchCount")]
    [InlineData("LoadBalancingInterval")]
    [InlineData("PartitionOwnershipExpiration")]
    [InlineData("StartFrom")]
    public void An_option_outside_its_bounds_is_refused_when_the_transport_is_built(string option)
    {
        var error = Assert.ThrowsAny<ArgumentException>(() => new EventHubsHarness(o => _ = option switch
        {
            "CheckpointInterval" => o.CheckpointInterval = TimeSpan.Zero,
            "MaxUnsettledEvents" => o.MaxUnsettledEvents = 0,
            "HandlerFailureDelay" => o.HandlerFailureDelay = TimeSpan.FromSeconds(-1),
            "MaxMessageBytes" => o.MaxMessageBytes = 0,
            "PrefetchCount" => o.PrefetchCount = -1,
            "LoadBalancingInterval" => o.LoadBalancingInterval = TimeSpan.Zero,
            "PartitionOwnershipExpiration" => o.PartitionOwnershipExpiration = TimeSpan.FromSeconds(59),
            "StartFrom" => o.StartFrom = (EventHubsStartPosition)9,
            _ => (object)0,
        }));

        Assert.Contains(option, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("-orders")]
    [InlineData("orders?x=1")]
    [InlineData("orders/ConsumerGroups/other")]
    public void A_name_that_is_not_an_entity_name_is_refused(string name)
    {
        Assert.ThrowsAny<ArgumentException>(() => new AzureEventHubsOptions().Hub("orders", name));
        Assert.ThrowsAny<ArgumentException>(() => new AzureEventHubsOptions().ConsumerGroup("orders", "billing", name));
    }

    [Fact]
    public async Task An_unmapped_name_that_is_not_an_entity_name_is_refused_and_says_how_to_map_it()
    {
        await using var harness = new EventHubsHarness();

        var hub = await Assert.ThrowsAsync<ArgumentException>(() => harness.SenderAsync("orders/v1"));
        var group = await Assert.ThrowsAsync<ArgumentException>(() => ReceiveAsync(harness, new SubscriptionDescriptor { Subscription = "billing service", Source = "orders" }));

        Assert.Contains("Hub(", hub.Message, StringComparison.Ordinal);
        Assert.Contains("ConsumerGroup(", group.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_name_mapped_twice_is_refused_and_the_default_group_is_accepted()
    {
        var options = new AzureEventHubsOptions().Hub("orders").ConsumerGroup("orders", "billing", "$Default");

        Assert.Throws<InvalidOperationException>(() => options.Hub("orders", "other"));
        Assert.Throws<InvalidOperationException>(() => options.ConsumerGroup("orders", "billing"));
    }

    [Fact]
    public async Task Registration_needs_a_namespace_a_container_and_no_secret()
    {
        var services = new ServiceCollection();
        services.AddSinewMessaging(b => b.UseInMemoryStore().UseAzureEventHubs("example.servicebus.windows.net", Container, new FakeCredential(), o => o.Hub("orders")));

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<AzureEventHubsTransport>();

        Assert.Equal("event-hubs", transport.Name);
        Assert.Same(transport, provider.GetRequiredService<ITransport>());
        Assert.Contains(provider.GetServices<IHostedService>(), s => s is EventHubsTopologyCheck);
    }

    [Theory]
    [InlineData(RealConnection)]
    [InlineData("https://contoso.servicebus.windows.net")]
    public void A_namespace_that_is_a_connection_string_or_a_url_is_refused_without_repeating_it(string ns)
    {
        var error = Assert.Throws<ArgumentException>(() => new ServiceCollection().AddSinewMessaging(b => b.UseAzureEventHubs(ns, Container)));

        Assert.DoesNotContain("top-secret", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://account.blob.core.windows.net/checkpoints")]
    [InlineData("https://account.blob.core.windows.net/checkpoints?sig=top-secret")]
    [InlineData("https://user:top-secret@account.blob.core.windows.net/checkpoints")]
    [InlineData("https://account.blob.core.windows.net")]
    [InlineData("https://account.blob.core.windows.net/checkpoints/folder")]
    [InlineData("/checkpoints")]
    public void A_checkpoint_address_that_is_not_a_plain_container_is_refused_without_repeating_it(string uri)
    {
        var error = Assert.Throws<ArgumentException>(() => new ServiceCollection().AddSinewMessaging(
            b => b.UseAzureEventHubs("example.servicebus.windows.net", new Uri(uri, UriKind.RelativeOrAbsolute))));

        Assert.DoesNotContain("top-secret", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RealConnection, "UseDevelopmentStorage=true")]
    [InlineData(EmulatorConnection, "DefaultEndpointsProtocol=https;AccountName=contoso;AccountKey=top-secret;EndpointSuffix=core.windows.net")]
    public void The_emulator_overload_refuses_a_real_namespace_and_a_real_storage_account(string connection, string storage)
    {
        var error = Assert.Throws<ArgumentException>(() => new ServiceCollection().AddSinewMessaging(b => b.UseAzureEventHubsEmulator(connection, storage)));

        Assert.DoesNotContain("top-secret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_emulator_overload_registers_the_transport_under_its_own_name()
    {
        var services = new ServiceCollection();
        services.AddSinewMessaging(b => b.UseInMemoryStore().UseAzureEventHubsEmulator(EmulatorConnection, "UseDevelopmentStorage=true"));

        await using var provider = services.BuildServiceProvider();

        Assert.Equal("event-hubs-emulator", provider.GetRequiredService<AzureEventHubsTransport>().Name);
    }

    private static async Task ReceiveAsync(EventHubsHarness harness, SubscriptionDescriptor subscription) =>
        await (await harness.Transport.CreateReceiverAsync(subscription, new Listener(null), CancellationToken.None)).DisposeAsync();

    private sealed class FakeCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("t", DateTimeOffset.MaxValue);

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => new(GetToken(requestContext, cancellationToken));
    }
}
