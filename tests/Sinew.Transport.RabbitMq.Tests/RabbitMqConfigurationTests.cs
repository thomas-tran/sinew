using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Sinew.Messaging;

namespace Sinew.Transport.RabbitMq.Tests;

/// <summary>Checks that need no broker: option validation, naming, refusals that happen before any connection, and the wire mapping.</summary>
public sealed class RabbitMqConfigurationTests
{
    private static readonly Uri Unreachable = new("amqp://guest:guest@127.0.0.1:1");

    private static RabbitMqTransport Transport(Action<RabbitMqOptions>? configure = null)
    {
        var options = new RabbitMqOptions();
        configure?.Invoke(options);
        return new RabbitMqTransport("rabbitmq", new ConnectionFactory { Uri = Unreachable }, options);
    }

    [Fact]
    public void The_defaults_declare_what_the_broker_does_and_does_not_do_for_Sinew()
    {
        var capabilities = Transport().Capabilities;

        Assert.Equal(SettlementModel.PerMessage, capabilities.Settlement);
        Assert.Equal(OrderingModel.SingleActiveConsumer, capabilities.Ordering);
        Assert.True(capabilities.NativeDeadLetter);
        Assert.False(capabilities.LeaseRenewal);
        Assert.False(capabilities.NativeDelayedDelivery);
        Assert.False(capabilities.PerKeyOrderingAcrossConsumers);
        Assert.Equal(16 * 1024 * 1024, capabilities.MaxMessageBytes);
    }

    [Fact]
    public void Turning_the_dead_letter_queue_off_is_declared()
    {
        Assert.False(Transport(o => o.DeadLetterQueue = false).Capabilities.NativeDeadLetter);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1023)]
    public void A_message_limit_below_one_kibibyte_is_refused(int limit)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Transport(o => o.MaxMessageBytes = limit));
    }

    [Fact]
    public void Retry_steps_must_exist_increase_and_be_whole_milliseconds()
    {
        Assert.Throws<ArgumentException>(() => Transport(o => o.RetryDelays.Clear()));
        Assert.Throws<ArgumentException>(() => Transport(o =>
        {
            o.RetryDelays.Clear();
            o.RetryDelays.Add(TimeSpan.FromSeconds(5));
            o.RetryDelays.Add(TimeSpan.FromSeconds(1));
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Transport(o =>
        {
            o.RetryDelays.Clear();
            o.RetryDelays.Add(TimeSpan.FromTicks(1));
        }));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(1001, 5)]
    [InlineData(5000, 5)]
    [InlineData(5001, 30)]
    [InlineData(3_600_000, 3600)]
    [InlineData(99_999_999, 3600)]
    public void A_retry_waits_the_smallest_step_that_is_not_shorter_and_the_last_step_for_longer_delays(int milliseconds, int expectedSeconds)
    {
        var step = Transport().StepFor(TimeSpan.FromMilliseconds(milliseconds));

        Assert.Equal(expectedSeconds, step.TotalSeconds, precision: 3);
    }

    [Fact]
    public void Auxiliary_queues_are_named_after_the_queue_they_serve()
    {
        Assert.Equal("orders.dead", RabbitMqTransport.DeadQueue("orders"));
        Assert.Equal("orders.retry.30000", RabbitMqTransport.RetryQueue("orders", TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task A_topic_template_is_refused_before_any_connection()
    {
        await using var transport = Transport();

        var error = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "d", TopicTemplate = "orders.{tenant}" }, CancellationToken.None));

        Assert.Contains("topic template", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ConsumerMode.ConsumerGroup)]
    [InlineData(ConsumerMode.ShareGroup)]
    [InlineData(ConsumerMode.Broadcast)]
    public async Task A_consumer_mode_other_than_competing_is_refused_before_any_connection(ConsumerMode mode)
    {
        await using var transport = Transport();

        var error = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "d", Mode = mode }, new NoSink(), CancellationToken.None));

        Assert.Contains(mode.ToString(), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Topic_patterns_are_refused_before_any_connection()
    {
        await using var transport = Transport();

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = "d", TopicPatterns = ["a.*"] }, new NoSink(), CancellationToken.None));
    }

    [Fact]
    public async Task A_name_reserved_by_the_broker_is_refused_before_any_connection()
    {
        await using var transport = Transport(o => o.Queue("orders", "amq.orders"));

        var error = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = "orders" }, CancellationToken.None));

        Assert.Contains("amq.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_destination_has_one_entity()
    {
        var options = new RabbitMqOptions().Queue("orders");

        Assert.Throws<InvalidOperationException>(() => options.Exchange("orders"));
    }

    [Fact]
    public void Requiring_a_bound_queue_for_a_destination_that_is_not_an_exchange_is_refused_by_name()
    {
        var unmapped = Assert.Throws<ArgumentException>(() => Transport(o => o.RequireBoundQueue("order-events")));
        var queue = Assert.Throws<ArgumentException>(() => Transport(o => o.Queue("orders").RequireBoundQueue("orders")));

        Assert.Contains("'order-events'", unmapped.Message, StringComparison.Ordinal);
        Assert.Contains("'orders'", queue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Requiring_a_bound_queue_does_not_depend_on_the_order_of_the_calls()
    {
        var error = Record.Exception(() => Transport(o => o.RequireBoundQueue("order-events").Exchange("order-events", "shop.order-events")));

        Assert.Null(error);
    }

    [Fact]
    public void The_registration_needs_automatic_recovery_on_the_connection_factory()
    {
        var services = new ServiceCollection();
        services.AddSinewMessaging(m => m.UseInMemoryStore().UseRabbitMq(_ => new ConnectionFactory { Uri = Unreachable, AutomaticRecoveryEnabled = false }));
        using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<RabbitMqTransport>());

        Assert.Contains("AutomaticRecoveryEnabled", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_registration_makes_the_transport_available_as_the_transport()
    {
        var services = new ServiceCollection();
        services.AddSinewMessaging(m => m.UseInMemoryStore().UseRabbitMq(Unreachable));
        await using var provider = services.BuildServiceProvider();

        Assert.Same(provider.GetRequiredService<RabbitMqTransport>(), provider.GetRequiredService<ITransport>());
        Assert.Equal("rabbitmq", provider.GetRequiredService<ITransport>().Name);
    }

    [Fact]
    public void A_header_in_the_transports_namespace_is_refused_on_send()
    {
        var envelope = new OutgoingEnvelope(
            "id", "t", "/s", null, null, null, null, null, "application/json",
            new Dictionary<string, string> { ["sinew.redeliveries"] = "9" }, new byte[] { 1 });

        var error = Assert.Throws<ArgumentException>(() => RabbitMqMessageMapping.ToProperties(envelope));

        Assert.Contains("sinew.redeliveries", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_message_is_persistent_and_carries_its_identity_in_the_amqp_properties()
    {
        var envelope = new OutgoingEnvelope(
            "id-1", "orders.placed", "/s", null, null, null, null, null, "application/json",
            new Dictionary<string, string> { ["ce-id"] = "id-1" }, new byte[] { 1 }, Subject: "orders.au", CorrelationId: "c-1");

        var properties = RabbitMqMessageMapping.ToProperties(envelope);

        Assert.Equal(DeliveryModes.Persistent, properties.DeliveryMode);
        Assert.Equal("id-1", properties.MessageId);
        Assert.Equal("c-1", properties.CorrelationId);
        Assert.Equal("orders.au", properties.Type);
        Assert.Equal("application/json", properties.ContentType);
    }

    [Theory]
    [InlineData(null, false, 1)]
    [InlineData(null, true, 2)]
    [InlineData(3L, true, 4)]
    public void The_delivery_count_is_the_brokers_count_plus_one(long? brokerCount, bool redelivered, int expected)
    {
        var headers = new Dictionary<string, object?>();
        if (brokerCount is { } count)
        {
            headers["x-delivery-count"] = count;
        }

        var args = Delivery(headers, redelivered);

        Assert.Equal(expected, RabbitMqMessageMapping.TotalDeliveries(args));
    }

    [Fact]
    public void The_delivery_count_keeps_growing_across_a_copy_made_for_a_retry()
    {
        var headers = new Dictionary<string, object?> { ["sinew.redeliveries"] = 2, ["x-delivery-count"] = 1L };

        Assert.Equal(4, RabbitMqMessageMapping.TotalDeliveries(Delivery(headers, redelivered: true)));
    }

    [Fact]
    public void Headers_are_read_as_text_and_the_brokers_and_the_transports_own_are_not_the_publishers()
    {
        var headers = new Dictionary<string, object?>
        {
            ["ce-id"] = "abc"u8.ToArray(),
            ["plain"] = "text",
            ["count"] = 7,
            ["flag"] = true,
            ["x-delivery-count"] = 3L,
            ["x-death"] = new List<object>(),
            ["sinew.redeliveries"] = 1,
            ["sinew.origin-message-id"] = "first-id",
        };

        var envelope = RabbitMqMessageMapping.ToEnvelope(Delivery(headers, redelivered: true, messageId: "copy-id"), new NoMessage());

        Assert.Equal("abc", envelope.Headers["ce-id"]);
        Assert.Equal("text", envelope.Headers["plain"]);
        Assert.Equal("7", envelope.Headers["count"]);
        Assert.Equal("true", envelope.Headers["flag"]);
        Assert.Equal(4, envelope.Headers.Count);
        Assert.Equal("first-id", envelope.NativeMessageId);
    }

    [Fact]
    public void A_copy_for_a_retry_keeps_the_message_and_drops_the_brokers_bookkeeping()
    {
        var source = new BasicProperties
        {
            MessageId = "m-1",
            ContentType = "application/json",
            Headers = new Dictionary<string, object?> { ["ce-id"] = "m-1", ["x-death"] = new List<object>(), ["x-delivery-count"] = 2L },
        };

        var copy = RabbitMqMessageMapping.CopyForRepublish(source, deliveries: 3, routingKey: "devices.pump-7.temperature");

        Assert.Equal("m-1", copy.MessageId);
        Assert.Equal("m-1", copy.Headers!["ce-id"]);
        Assert.Equal(3, copy.Headers["sinew.redeliveries"]);
        Assert.Equal("m-1", copy.Headers["sinew.origin-message-id"]);
        Assert.Equal("devices.pump-7.temperature", copy.Headers["sinew.origin-routing-key"]);
        Assert.False(copy.Headers.ContainsKey("x-death"));
        Assert.False(copy.Headers.ContainsKey("x-delivery-count"));
    }

    private static BasicDeliverEventArgs Delivery(Dictionary<string, object?> headers, bool redelivered, string messageId = "m")
    {
        var properties = new BasicProperties { MessageId = messageId, Headers = headers };
        return new BasicDeliverEventArgs("tag", 1, redelivered, string.Empty, "q", properties, new byte[] { 1 });
    }

    private sealed class NoSink : IMessageSink
    {
        public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct) => new(SettlementDecision.Complete);
    }

    private sealed class NoMessage : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }
}
