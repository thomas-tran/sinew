using System;
using System.Linq;
using System.Threading.Tasks;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>How an outgoing envelope becomes a Service Bus message, against the in-memory fake namespace.</summary>
public sealed class SenderTests
{
    private static ServiceBusHarness Plain(Action<AzureServiceBusOptions>? configure = null)
    {
        var harness = new ServiceBusHarness(configure);
        harness.Broker.AddQueue("orders");
        return harness;
    }

    [Fact]
    public async Task Send_maps_the_envelope_to_native_message_properties_and_keeps_the_payload_bytes()
    {
        await using var harness = Plain();
        var id = ServiceBusHarness.NewId();
        var payload = Enumerable.Range(0, 200).Select(i => (byte)i).ToArray();

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(id, payload, subject: "order.placed", correlationId: "corr-1"));

        var stored = Assert.Single(harness.Broker.Get("orders").Pending());
        Assert.Equal(id, stored.MessageId);
        Assert.Equal("application/octet-stream", stored.ContentType);
        Assert.Equal("order.placed", stored.Subject);
        Assert.Equal("corr-1", stored.CorrelationId);
        Assert.Equal(payload, stored.Body);
        Assert.Equal(id, stored.Properties["ce_id"]);
    }

    [Fact]
    public async Task Send_with_a_future_delivery_time_schedules_the_message()
    {
        await using var harness = Plain();
        var at = DateTimeOffset.UtcNow.AddHours(1);

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), deliverAt: at));

        Assert.Equal(at, Assert.Single(harness.Broker.Get("orders").Pending()).ScheduledAt);
    }

    [Fact]
    public async Task Send_with_a_delivery_time_in_the_past_is_not_scheduled()
    {
        await using var harness = Plain();

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), deliverAt: DateTimeOffset.UtcNow.AddMinutes(-5)));

        Assert.Null(Assert.Single(harness.Broker.Get("orders").Pending()).ScheduledAt);
    }

    [Fact]
    public async Task Send_to_a_session_entity_uses_the_ordering_key_as_the_session_id()
    {
        await using var harness = new ServiceBusHarness(o => o.Queue("orders", requiresSession: true));
        harness.Broker.AddQueue("orders", requiresSession: true);

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), orderingKey: "order-17"));

        Assert.Equal("order-17", Assert.Single(harness.Broker.Get("orders").Pending()).SessionId);
    }

    [Fact]
    public async Task Send_to_a_session_entity_without_an_ordering_key_fails_naming_the_message_and_sends_the_ones_before_it()
    {
        await using var harness = new ServiceBusHarness(o => o.Queue("orders", requiresSession: true));
        harness.Broker.AddQueue("orders", requiresSession: true);
        var ids = Enumerable.Range(0, 3).Select(_ => ServiceBusHarness.NewId()).ToArray();

        var error = await Assert.ThrowsAsync<SendBatchException>(async () => await harness.SendAsync(
            "orders",
            ServiceBusHarness.Envelope(ids[0], orderingKey: "k"),
            ServiceBusHarness.Envelope(ids[1]),
            ServiceBusHarness.Envelope(ids[2], orderingKey: "k")));

        Assert.Equal([1, 2], error.FailedIndexes);
        Assert.Contains("ordering key", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([ids[0]], harness.Broker.Get("orders").Pending().Select(m => m.MessageId));
    }

    [Fact]
    public async Task Send_with_an_ordering_key_to_an_entity_without_sessions_does_not_set_a_session_id()
    {
        await using var harness = Plain();

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), orderingKey: "order-17"));

        Assert.Null(Assert.Single(harness.Broker.Get("orders").Pending()).SessionId);
    }

    [Fact]
    public async Task A_batch_larger_than_one_service_bus_batch_is_split_and_every_message_is_delivered_in_order()
    {
        await using var harness = Plain();
        var ids = Enumerable.Range(0, 12).Select(_ => ServiceBusHarness.NewId()).ToArray();

        await harness.SendAsync("orders", ids.Select(id => ServiceBusHarness.Envelope(id, new byte[100 * 1024])).ToArray());

        Assert.Equal(ids, harness.Broker.Get("orders").Pending().Select(m => m.MessageId));
    }

    [Fact]
    public async Task A_message_over_the_size_limit_is_reported_with_the_messages_after_it_and_the_ones_before_are_sent()
    {
        await using var harness = Plain();
        var ids = Enumerable.Range(0, 3).Select(_ => ServiceBusHarness.NewId()).ToArray();

        var error = await Assert.ThrowsAsync<SendBatchException>(async () => await harness.SendAsync(
            "orders",
            ServiceBusHarness.Envelope(ids[0]),
            ServiceBusHarness.Envelope(ids[1], new byte[300 * 1024]),
            ServiceBusHarness.Envelope(ids[2])));

        Assert.Equal([1, 2], error.FailedIndexes);
        Assert.Contains(ids[1], error.Message, StringComparison.Ordinal);
        Assert.Equal([ids[0]], harness.Broker.Get("orders").Pending().Select(m => m.MessageId));
    }

    [Fact]
    public async Task A_message_sent_to_a_topic_reaches_every_subscription()
    {
        await using var harness = new ServiceBusHarness(o => o.Topic("events", "order-events"));
        harness.Broker.AddTopic("order-events");
        harness.Broker.AddSubscription("order-events", "billing");
        harness.Broker.AddSubscription("order-events", "shipping");

        await harness.SendAsync("events", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));

        Assert.Single(harness.Broker.Get("order-events/billing").Pending());
        Assert.Single(harness.Broker.Get("order-events/shipping").Pending());
    }

    [Fact]
    public async Task Sending_the_same_message_id_twice_within_the_window_is_stored_once()
    {
        await using var harness = new ServiceBusHarness(o => o.DuplicateDetectionWindow = TimeSpan.FromMinutes(10));
        harness.Broker.AddQueue("orders", duplicateWindow: TimeSpan.FromMinutes(10));
        var id = ServiceBusHarness.NewId();

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(id));
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(id));

        Assert.Single(harness.Broker.Get("orders").Pending());
    }
}
