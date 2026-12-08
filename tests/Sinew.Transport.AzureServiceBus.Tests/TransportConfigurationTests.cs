using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>Configuration the adapter cannot honour fails when the transport is built or a sender or receiver is created, which is startup.</summary>
public sealed class TransportConfigurationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceBusHarness Plain(Action<AzureServiceBusOptions>? configure = null)
    {
        var harness = new ServiceBusHarness(configure);
        harness.Broker.AddQueue("orders");
        return harness;
    }

    private sealed class NullSink : IMessageSink
    {
        public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct) => new(SettlementDecision.Complete);
    }

    [Fact]
    public async Task Capabilities_declare_what_service_bus_does_for_a_plain_queue()
    {
        await using var harness = Plain();

        var capabilities = harness.Transport.Capabilities;

        Assert.Equal(SettlementModel.PerMessage, capabilities.Settlement);
        Assert.Equal(OrderingModel.None, capabilities.Ordering);
        Assert.False(capabilities.PerKeyOrderingAcrossConsumers);
        Assert.False(capabilities.NativeDeduplication);
        Assert.Null(capabilities.DeduplicationWindow);
        Assert.True(capabilities.NativeDelayedDelivery);
        Assert.Null(capabilities.MaxDelay);
        Assert.True(capabilities.NativeDeadLetter);
        Assert.True(capabilities.LeaseRenewal);
        Assert.Equal(256 * 1024, capabilities.MaxMessageBytes);
        Assert.False(capabilities.BrokerSideFiltering);
    }

    [Fact]
    public async Task Capabilities_declare_duplicate_detection_only_when_a_window_is_configured()
    {
        await using var harness = Plain(o => o.DuplicateDetectionWindow = TimeSpan.FromMinutes(10));

        Assert.True(harness.Transport.Capabilities.NativeDeduplication);
        Assert.Equal(TimeSpan.FromMinutes(10), harness.Transport.Capabilities.DeduplicationWindow);
    }

    [Fact]
    public async Task Capabilities_declare_per_key_ordering_across_consumers_only_when_a_session_destination_exists()
    {
        await using var harness = Plain(o => o.Queue("ordered", requiresSession: true));

        Assert.Equal(OrderingModel.MessageGroup, harness.Transport.Capabilities.Ordering);
        Assert.True(harness.Transport.Capabilities.PerKeyOrderingAcrossConsumers);
    }

    [Fact]
    public async Task The_maximum_message_size_follows_the_option_for_premium_namespaces()
    {
        await using var harness = Plain(o => o.MaxMessageBytes = 10 * 1024 * 1024);

        Assert.Equal(10 * 1024 * 1024, harness.Transport.Capabilities.MaxMessageBytes);
    }

    [Fact]
    public async Task An_ordered_route_without_a_session_destination_is_refused_and_says_how_to_get_ordering()
    {
        await using var harness = Plain();

        var error = await Assert.ThrowsAsync<NotSupportedException>(async () => await harness.SenderAsync("orders", ordered: true));

        Assert.Contains("requiresSession", error.Message, StringComparison.Ordinal);
        Assert.Contains("orders", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_ordered_route_to_a_session_destination_is_accepted()
    {
        await using var harness = new ServiceBusHarness(o => o.Queue("orders", requiresSession: true));
        harness.Broker.AddQueue("orders", requiresSession: true);

        Assert.NotNull(await harness.SenderAsync("orders", ordered: true));
    }

    [Fact]
    public async Task An_ordered_subscription_without_a_session_destination_is_refused()
    {
        await using var harness = Plain();

        var error = await Assert.ThrowsAsync<NotSupportedException>(async () => await harness.ListenAsync("orders", ordered: true));

        Assert.Contains("requiresSession", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_route_with_a_topic_template_is_refused()
    {
        await using var harness = Plain();

        var error = await Assert.ThrowsAsync<NotSupportedException>(async () => await harness.Transport.CreateSenderAsync(
            new SenderDescriptor { Route = "orders", Destination = "orders", TopicTemplate = "orders.{region}" }, Ct));

        Assert.Contains("topic template", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_subscription_with_topic_patterns_is_refused_because_no_filters_are_created()
    {
        await using var harness = Plain();

        var error = await Assert.ThrowsAsync<NotSupportedException>(async () => await harness.Transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "s", Source = "orders", TopicPatterns = ["orders.*"] }, new NullSink(), Ct));

        Assert.Contains("filter", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(ConsumerMode.ConsumerGroup)]
    [InlineData(ConsumerMode.ShareGroup)]
    [InlineData(ConsumerMode.Broadcast)]
    public async Task A_consumer_mode_other_than_competing_is_refused(ConsumerMode mode)
    {
        await using var harness = Plain();

        var error = await Assert.ThrowsAsync<NotSupportedException>(async () => await harness.Transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "s", Source = "orders", Mode = mode }, new NullSink(), Ct));

        Assert.Contains(mode.ToString(), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_handler_timeout_longer_than_the_maximum_lock_renewal_is_refused()
    {
        await using var harness = Plain(o => o.MaxLockRenewal = TimeSpan.FromMinutes(5));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.Transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "s", Source = "orders", HandlerTimeout = TimeSpan.FromMinutes(10) }, new NullSink(), Ct));

        Assert.Contains(nameof(AzureServiceBusOptions.MaxLockRenewal), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_receiver_needs_at_least_one_message_in_flight()
    {
        await using var harness = Plain();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await harness.Transport.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "s", Source = "orders", MaxInFlight = 0 }, new NullSink(), Ct));
    }

    [Fact]
    public void A_transport_that_checks_the_topology_needs_an_administration_client()
    {
        var broker = new Fakes.FakeBroker(TimeProvider.System);

        var error = Assert.Throws<ArgumentException>(() => new AzureServiceBusTransport("bus", new Fakes.FakeServiceBusClient(broker), administration: null));

        Assert.Contains(nameof(ServiceBusTopologyMode.ExistingUnchecked), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_transport_in_unchecked_mode_needs_no_administration_client()
    {
        var broker = new Fakes.FakeBroker(TimeProvider.System);

        var transport = new AzureServiceBusTransport(
            "bus", new Fakes.FakeServiceBusClient(broker), administration: null, new AzureServiceBusOptions { Topology = ServiceBusTopologyMode.ExistingUnchecked });

        Assert.Equal("bus", transport.Name);
    }

    [Theory]
    [InlineData("LockRenewInterval", 0)]
    [InlineData("MaxLockRenewal", 1)]
    [InlineData("LockDuration", 1)]
    [InlineData("MaxDeliveryCount", 0)]
    [InlineData("MaxMessageBytes", 0)]
    [InlineData("PrefetchCount", -1)]
    [InlineData("ReceiveWait", 0)]
    [InlineData("MinFailureBackoff", 0)]
    public void An_option_outside_its_bounds_is_refused_when_the_transport_is_built(string option, int value)
    {
        var broker = new Fakes.FakeBroker(TimeProvider.System);
        var options = new AzureServiceBusOptions();
        switch (option)
        {
            case "LockRenewInterval": options.LockRenewInterval = TimeSpan.FromSeconds(value); break;
            case "MaxLockRenewal": options.MaxLockRenewal = TimeSpan.FromSeconds(value); break;
            case "LockDuration": options.LockDuration = TimeSpan.FromSeconds(value); break;
            case "MaxDeliveryCount": options.MaxDeliveryCount = value; break;
            case "MaxMessageBytes": options.MaxMessageBytes = value; break;
            case "PrefetchCount": options.PrefetchCount = value; break;
            case "ReceiveWait": options.ReceiveWait = TimeSpan.FromSeconds(value); break;
            case "MinFailureBackoff": options.MinFailureBackoff = TimeSpan.FromSeconds(value); break;
            default: throw new ArgumentOutOfRangeException(nameof(option));
        }

        var error = Assert.ThrowsAny<ArgumentException>(() => new AzureServiceBusTransport("bus", new Fakes.FakeServiceBusClient(broker), new Fakes.FakeAdministrationClient(broker), options));

        Assert.Contains(option, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_destination_mapped_twice_is_refused()
    {
        var options = new AzureServiceBusOptions().Queue("orders");

        Assert.Throws<InvalidOperationException>(() => options.Topic("orders", "orders-topic"));
    }

    [Fact]
    public void A_subscription_of_a_destination_that_is_not_a_topic_is_refused_when_the_transport_is_built()
    {
        var broker = new Fakes.FakeBroker(TimeProvider.System);
        var options = new AzureServiceBusOptions().Queue("orders").Subscription("orders", "billing");

        var error = Assert.Throws<InvalidOperationException>(() => new AzureServiceBusTransport("bus", new Fakes.FakeServiceBusClient(broker), new Fakes.FakeAdministrationClient(broker), options));

        Assert.Contains("orders", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disposing_the_transport_disposes_the_client()
    {
        var harness = Plain();

        await harness.DisposeAsync();

        Assert.True(harness.Client.Disposed);
    }

    [Fact]
    public async Task Registration_with_a_namespace_and_a_credential_registers_the_transport_without_any_connection_string()
    {
        var services = new ServiceCollection();
        services.AddSinewMessaging(b => b.UseInMemoryStore().UseAzureServiceBus("example.servicebus.windows.net", new FakeCredential(), o => o.Queue("orders")));

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<AzureServiceBusTransport>();
        Assert.Equal("service-bus", transport.Name);
        Assert.Same(transport, provider.GetRequiredService<ITransport>());
    }

    [Fact]
    public void The_managed_identity_overload_takes_a_namespace_and_a_credential_and_no_secret()
    {
        var method = typeof(AzureServiceBusRegistration).GetMethods().Single(m => m.Name == nameof(AzureServiceBusRegistration.UseAzureServiceBus));

        var parameters = method.GetParameters().Select(p => p.ParameterType).ToArray();

        Assert.Contains(typeof(TokenCredential), parameters);
        Assert.DoesNotContain(method.GetParameters(), p => p.Name!.Contains("connection", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_only_connection_string_overload_is_named_for_the_emulator()
    {
        var withConnectionString = typeof(AzureServiceBusRegistration).GetMethods()
            .Where(m => m.GetParameters().Any(p => p.Name!.Contains("connection", StringComparison.OrdinalIgnoreCase)))
            .Select(m => m.Name)
            .Distinct()
            .ToArray();

        Assert.Equal([nameof(AzureServiceBusRegistration.UseAzureServiceBusEmulator)], withConnectionString);
    }

    private sealed class FakeCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("t", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => new(GetToken(requestContext, cancellationToken));
    }
}
