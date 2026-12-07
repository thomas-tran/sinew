using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Queues;
using Sinew.Messaging;

namespace Sinew.Transport.AzureStorageQueues.Tests;

/// <summary>
/// Configuration that Storage Queues cannot honour must fail when the transport is built or a sender or receiver is created,
/// which is startup. None of these cases reaches the network: the factory points at the development-storage address and the
/// validation runs before the first request.
/// </summary>
public sealed class TransportConfigurationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AzureStorageQueuesTransport Create(Action<AzureStorageQueuesOptions>? configure = null)
    {
        var options = new AzureStorageQueuesOptions();
        configure?.Invoke(options);
        return new AzureStorageQueuesTransport("queues", o => new QueueServiceClient("UseDevelopmentStorage=true", o), options);
    }

    private sealed class NullSink : IMessageSink
    {
        public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct) => new(SettlementDecision.Complete);
    }

    [Fact]
    public void Capabilities_declare_what_storage_queues_lacks()
    {
        var capabilities = Create().Capabilities;

        Assert.Equal(SettlementModel.PerMessage, capabilities.Settlement);
        Assert.Equal(OrderingModel.None, capabilities.Ordering);
        Assert.False(capabilities.NativeDeduplication);
        Assert.Null(capabilities.DeduplicationWindow);
        Assert.False(capabilities.NativeDeadLetter);
        Assert.False(capabilities.BrokerSideFiltering);
        Assert.False(capabilities.PerKeyOrderingAcrossConsumers);
    }

    [Fact]
    public void Capabilities_declare_native_delay_up_to_seven_days_and_lease_renewal()
    {
        var capabilities = Create().Capabilities;

        Assert.True(capabilities.NativeDelayedDelivery);
        Assert.Equal(TimeSpan.FromDays(7), capabilities.MaxDelay);
        Assert.True(capabilities.LeaseRenewal);
    }

    [Fact]
    public void Capabilities_declare_the_largest_frame_whose_base64_form_fits_64_KiB()
    {
        Assert.Equal(48 * 1024, Create().Capabilities.MaxMessageBytes);
    }

    [Fact]
    public void The_transport_has_the_configured_name()
    {
        Assert.Equal("queues", Create().Name);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(604801)]
    public void A_visibility_timeout_outside_1_second_to_7_days_is_refused(int seconds)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => Create(o => o.VisibilityTimeout = TimeSpan.FromSeconds(seconds)));

        Assert.Contains(nameof(AzureStorageQueuesOptions.VisibilityTimeout), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_max_lease_renewal_shorter_than_the_visibility_timeout_is_refused()
    {
        var error = Assert.Throws<ArgumentException>(() => Create(o =>
        {
            o.VisibilityTimeout = TimeSpan.FromSeconds(60);
            o.MaxLeaseRenewal = TimeSpan.FromSeconds(30);
        }));

        Assert.Contains(nameof(AzureStorageQueuesOptions.MaxLeaseRenewal), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_poll_interval_range_that_is_empty_or_not_positive_is_refused()
    {
        Assert.Throws<ArgumentException>(() => Create(o => o.MinPollInterval = TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => Create(o =>
        {
            o.MinPollInterval = TimeSpan.FromSeconds(3);
            o.MaxPollInterval = TimeSpan.FromSeconds(1);
        }));
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("shop-orders-2")]
    [InlineData("abc")]
    [InlineData("0orders")]
    public void Valid_queue_names_resolve_unchanged(string destination)
    {
        Assert.Equal(destination, Create().ResolveQueueName(destination));
    }

    [Theory]
    [InlineData("ab", "3 to 63")]
    [InlineData("Orders", "lower-case")]
    [InlineData("payments.commands", "lower-case letters, digits and hyphens")]
    [InlineData("orders_events", "lower-case letters, digits and hyphens")]
    [InlineData("-orders", "start and end")]
    [InlineData("orders-", "start and end")]
    [InlineData("or--ders", "consecutive hyphens")]
    public void Invalid_queue_names_are_refused_with_the_rule_and_the_destination(string destination, string rule)
    {
        var error = Assert.Throws<ArgumentException>(() => Create().ResolveQueueName(destination));

        Assert.Contains(rule, error.Message, StringComparison.Ordinal);
        Assert.Contains(destination, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_name_of_64_characters_is_refused_and_one_of_63_is_accepted()
    {
        var transport = Create();

        Assert.Equal(new string('a', 63), transport.ResolveQueueName(new string('a', 63)));
        Assert.Throws<ArgumentException>(() => transport.ResolveQueueName(new string('a', 64)));
    }

    [Fact]
    public void The_prefix_is_put_in_front_of_the_destination_and_the_result_is_validated()
    {
        Assert.Equal("shop-orders", Create(o => o.QueueNamePrefix = "shop-").ResolveQueueName("orders"));
        Assert.Throws<ArgumentException>(() => Create(o => o.QueueNamePrefix = "Shop-").ResolveQueueName("orders"));
    }

    [Fact]
    public void A_mapped_destination_uses_its_entry_and_not_the_prefix()
    {
        var transport = Create(o =>
        {
            o.QueueNamePrefix = "shop-";
            o.QueueNames["payments.commands"] = "payments-commands";
        });

        Assert.Equal("payments-commands", transport.ResolveQueueName("payments.commands"));
        Assert.Equal("shop-orders", transport.ResolveQueueName("orders"));
    }

    [Fact]
    public void A_mapped_name_is_validated_not_rewritten()
    {
        var transport = Create(o => o.QueueNames["payments.commands"] = "Payments.Commands");

        Assert.Throws<ArgumentException>(() => transport.ResolveQueueName("payments.commands"));
    }

    [Fact]
    public async Task A_sender_for_an_invalid_queue_name_fails_before_any_request()
    {
        var transport = Create();

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "Payments.Commands" }, Ct));
    }

    [Fact]
    public async Task An_ordered_route_is_refused_at_startup()
    {
        var error = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await Create().CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "orders", Ordered = true }, Ct));

        Assert.Contains("order", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Service Bus", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_route_with_a_topic_template_is_refused_at_startup()
    {
        var error = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await Create().CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "orders", TopicTemplate = "orders.{Region}" }, Ct));

        Assert.Contains("topic", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_ordered_subscription_is_refused_at_startup()
    {
        var error = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await Create().CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "orders", Ordered = true }, new NullSink(), Ct));

        Assert.Contains("order", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_subscription_with_topic_patterns_is_refused_at_startup()
    {
        var error = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await Create().CreateReceiverAsync(
                new SubscriptionDescriptor { Subscription = "s", Source = "orders", TopicPatterns = ["orders.au.*"] }, new NullSink(), Ct));

        Assert.Contains("topic", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(ConsumerMode.ConsumerGroup)]
    [InlineData(ConsumerMode.ShareGroup)]
    [InlineData(ConsumerMode.Broadcast)]
    public async Task A_consumer_mode_other_than_competing_is_refused_at_startup(ConsumerMode mode)
    {
        var error = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await Create().CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "orders", Mode = mode }, new NullSink(), Ct));

        Assert.Contains(mode.ToString(), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_subscription_that_allows_no_message_in_flight_is_refused()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await Create().CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "orders", MaxInFlight = 0 }, new NullSink(), Ct));
    }

    [Fact]
    public async Task A_subscription_with_a_handler_timeout_longer_than_the_max_lease_renewal_is_refused()
    {
        var transport = Create(o => o.MaxLeaseRenewal = TimeSpan.FromMinutes(5));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await transport.CreateReceiverAsync(
                new SubscriptionDescriptor { Subscription = "s", Source = "orders", HandlerTimeout = TimeSpan.FromMinutes(10) }, new NullSink(), Ct));

        Assert.Contains(nameof(AzureStorageQueuesOptions.MaxLeaseRenewal), error.Message, StringComparison.Ordinal);
    }
}
