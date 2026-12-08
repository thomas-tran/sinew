using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>Existing-topology mode (SG-06): nothing is created, every entity is checked, a failure names the entity.</summary>
public sealed class TopologyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Existing_mode_with_a_missing_queue_fails_a_sender_and_names_the_queue()
    {
        await using var harness = new ServiceBusHarness();

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.SenderAsync("orders"));

        Assert.Equal("orders", error.EntityName);
        Assert.Contains("queue 'orders'", error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(ServiceBusTopologyMode.CreateMissing), error.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Broker.Mutations);
    }

    [Fact]
    public async Task Existing_mode_with_a_missing_queue_fails_a_receiver_and_names_the_queue()
    {
        await using var harness = new ServiceBusHarness();

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.ListenAsync("orders"));

        Assert.Equal("orders", error.EntityName);
    }

    [Fact]
    public async Task Existing_mode_with_a_missing_topic_names_the_topic()
    {
        await using var harness = new ServiceBusHarness(o => o.Topic("events", "order-events"));

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.SenderAsync("events"));

        Assert.Equal("order-events", error.EntityName);
        Assert.Contains("topic 'order-events'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Existing_mode_with_a_missing_subscription_names_the_topic_and_the_subscription()
    {
        await using var harness = new ServiceBusHarness(o => o.Topic("events", "order-events"));
        harness.Broker.AddTopic("order-events");

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.ListenAsync("events", consumer: "billing"));

        Assert.Equal("order-events/billing", error.EntityName);
        Assert.Contains("subscription 'billing'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_consumer_name_is_the_subscription_name_unless_it_is_mapped()
    {
        await using var harness = new ServiceBusHarness(o => o.Topic("events", "order-events").Subscription("events", "billing-service.order-placed", "billing"));
        harness.Broker.AddTopic("order-events");
        harness.Broker.AddSubscription("order-events", "billing");

        var listener = await harness.ListenAsync("events", consumer: "billing-service.order-placed");
        harness.Broker.Enqueue("order-events", new ServiceBusMessage("{}") { MessageId = "m" });

        Assert.NotNull(await listener.NextAsync());
    }

    [Fact]
    public async Task Existing_mode_changes_nothing_when_every_entity_exists()
    {
        await using var harness = new ServiceBusHarness(o => o.Queue("orders").Topic("events", "order-events").Subscription("events", "billing"));
        harness.Broker.AddQueue("orders");
        harness.Broker.AddTopic("order-events");
        harness.Broker.AddSubscription("order-events", "billing");

        await harness.Transport.PrepareTopologyAsync(Ct);
        await harness.SenderAsync("orders");
        await harness.ListenAsync("events", consumer: "billing");

        Assert.Empty(harness.Broker.Mutations);
        Assert.NotEmpty(harness.Broker.Reads);
    }

    [Fact]
    public async Task Preparing_the_topology_checks_a_topic_that_only_has_senders_and_every_declared_subscription()
    {
        await using var harness = new ServiceBusHarness(o => o.Topic("events", "order-events").Subscription("events", "billing").Subscription("events", "shipping"));
        harness.Broker.AddTopic("order-events");
        harness.Broker.AddSubscription("order-events", "billing");

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.Transport.PrepareTopologyAsync(Ct));

        Assert.Equal("order-events/shipping", error.EntityName);
    }

    [Fact]
    public async Task The_startup_check_fails_the_host_start_with_the_entity_name()
    {
        await using var harness = new ServiceBusHarness(o => o.Queue("orders"));
        var check = new ServiceBusTopologyCheck(harness.Transport);

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await check.StartAsync(Ct));

        Assert.Equal("orders", error.EntityName);
    }

    [Fact]
    public async Task A_queue_that_requires_sessions_is_refused_when_the_destination_is_not_configured_for_them()
    {
        await using var harness = new ServiceBusHarness(o => o.Queue("orders"));
        harness.Broker.AddQueue("orders", requiresSession: true);

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.SenderAsync("orders"));

        Assert.Equal("orders", error.EntityName);
        Assert.Contains("requires sessions", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_queue_without_sessions_is_refused_when_the_destination_is_configured_for_them()
    {
        await using var harness = new ServiceBusHarness(o => o.Queue("orders", requiresSession: true));
        harness.Broker.AddQueue("orders");

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.SenderAsync("orders"));

        Assert.Contains("does not require sessions", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_subscription_whose_session_setting_differs_is_refused()
    {
        await using var harness = new ServiceBusHarness(o => o.Topic("events", "order-events", requiresSession: true));
        harness.Broker.AddTopic("order-events");
        harness.Broker.AddSubscription("order-events", "billing");

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.ListenAsync("events", consumer: "billing"));

        Assert.Equal("order-events/billing", error.EntityName);
    }

    [Fact]
    public async Task Duplicate_detection_is_required_when_a_window_is_configured_and_the_queue_has_none()
    {
        await using var harness = new ServiceBusHarness(o => o.DuplicateDetectionWindow = TimeSpan.FromMinutes(10));
        harness.Broker.AddQueue("orders");

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.SenderAsync("orders"));

        Assert.Contains("duplicate detection", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_duplicate_detection_window_shorter_than_the_configured_one_is_refused()
    {
        await using var harness = new ServiceBusHarness(o => o.DuplicateDetectionWindow = TimeSpan.FromMinutes(10));
        harness.Broker.AddQueue("orders", duplicateWindow: TimeSpan.FromMinutes(1));

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.SenderAsync("orders"));

        Assert.Contains("window", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_lock_duration_too_short_for_the_renew_interval_is_refused_for_a_receiver()
    {
        await using var harness = new ServiceBusHarness(o => o.LockRenewInterval = TimeSpan.FromSeconds(20));
        harness.Broker.AddQueue("orders", lockDuration: TimeSpan.FromSeconds(30));

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.ListenAsync("orders"));

        Assert.Equal("orders", error.EntityName);
        Assert.Contains(nameof(AzureServiceBusOptions.LockRenewInterval), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_missing_mode_creates_a_queue_a_topic_and_a_subscription_with_the_configured_settings()
    {
        await using var harness = new ServiceBusHarness(o =>
        {
            o.Topology = ServiceBusTopologyMode.CreateMissing;
            o.DuplicateDetectionWindow = TimeSpan.FromMinutes(5);
            o.LockDuration = TimeSpan.FromSeconds(45);
            o.MaxDeliveryCount = 7;
            o.Queue("orders", requiresSession: true).Topic("events", "order-events").Subscription("events", "billing");
        });

        await harness.Transport.PrepareTopologyAsync(Ct);

        Assert.Equal(["create-queue:orders", "create-topic:order-events", "create-subscription:order-events/billing"], harness.Broker.Mutations);
        var queue = harness.Broker.Get("orders");
        Assert.True(queue.RequiresSession);
        Assert.Equal(TimeSpan.FromMinutes(5), queue.DuplicateWindow);
        Assert.Equal(TimeSpan.FromSeconds(45), queue.LockDuration);
        Assert.Equal(7, queue.MaxDeliveryCount);
        Assert.Equal(TimeSpan.FromMinutes(5), harness.Broker.TopicDuplicateWindows["order-events"]);
    }

    [Fact]
    public async Task Create_missing_mode_leaves_entities_that_exist_alone_and_a_second_run_creates_nothing()
    {
        await using var harness = new ServiceBusHarness(o => { o.Topology = ServiceBusTopologyMode.CreateMissing; o.Queue("orders"); });
        harness.Broker.AddQueue("orders");

        await harness.Transport.PrepareTopologyAsync(Ct);
        await harness.Transport.PrepareTopologyAsync(Ct);

        Assert.Empty(harness.Broker.Mutations);
    }

    [Fact]
    public async Task Create_missing_mode_still_refuses_an_existing_entity_whose_settings_differ()
    {
        await using var harness = new ServiceBusHarness(o => { o.Topology = ServiceBusTopologyMode.CreateMissing; o.Queue("orders", requiresSession: true); });
        harness.Broker.AddQueue("orders");

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.Transport.PrepareTopologyAsync(Ct));

        Assert.Equal("orders", error.EntityName);
        Assert.Empty(harness.Broker.Mutations);
    }

    [Fact]
    public async Task Create_missing_mode_treats_an_entity_created_by_someone_else_in_the_meantime_as_existing()
    {
        await using var harness = new ServiceBusHarness(o => { o.Topology = ServiceBusTopologyMode.CreateMissing; o.Queue("orders"); });
        harness.Administration.OnBeforeCreate = () => harness.Broker.AddQueue("orders");

        await harness.Transport.PrepareTopologyAsync(Ct);

        Assert.True(harness.Broker.QueueExists("orders"));
    }

    [Fact]
    public async Task Unchecked_mode_makes_no_management_calls_and_sends_to_an_entity_that_exists()
    {
        await using var harness = new ServiceBusHarness(o => o.Topology = ServiceBusTopologyMode.ExistingUnchecked);
        harness.Broker.AddQueue("orders");

        await harness.Transport.PrepareTopologyAsync(Ct);
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(ServiceBusHarness.NewId()));

        Assert.Empty(harness.Broker.Reads);
        Assert.Empty(harness.Broker.Mutations);
    }

    [Fact]
    public async Task A_management_call_the_identity_may_not_make_fails_with_the_entity_the_right_it_needs_and_the_way_out()
    {
        await using var harness = new ServiceBusHarness();
        harness.Administration.FailWith = new UnauthorizedAccessException("401");
        harness.Broker.AddQueue("orders");

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.SenderAsync("orders"));

        Assert.Equal("orders", error.EntityName);
        Assert.Contains("Azure Service Bus Data Owner", error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(ServiceBusTopologyMode.ExistingUnchecked), error.Message, StringComparison.Ordinal);
        Assert.IsType<UnauthorizedAccessException>(error.InnerException);
    }

    [Fact]
    public async Task A_management_call_the_service_rejects_for_a_setting_names_the_setting_and_does_not_blame_the_role()
    {
        // The administration client reports a 400 from the service as an ArgumentException that carries the service's text. The
        // emulator answers this way for a duplicate detection window above 5 minutes (observed in EmulatorTopologyTests); a missing
        // role is a 401 or 403 and reads differently, so advice about the role would send the reader to the wrong place.
        await using var harness = new ServiceBusHarness(o => o.Topology = ServiceBusTopologyMode.CreateMissing);
        harness.Administration.FailWith = new ArgumentException("SubCode=40000. The value supplied must be between 00:00:05 and 00:05:00.", "DuplicateDetectionHistoryTimeWindow");

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.SenderAsync("orders"));

        Assert.Equal("orders", error.EntityName);
        Assert.Contains("rejected", error.Message, StringComparison.Ordinal);
        Assert.Contains("DuplicateDetectionHistoryTimeWindow", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Data Owner", error.Message, StringComparison.Ordinal);
        Assert.IsType<ArgumentException>(error.InnerException);
    }

    [Fact]
    public async Task A_verified_entity_is_not_read_again_by_the_next_sender_or_receiver()
    {
        await using var harness = new ServiceBusHarness();
        harness.Broker.AddQueue("orders");

        // A sender and a receiver check different things of the queue, so each role is read once.
        await harness.SenderAsync("orders");
        await harness.ListenAsync("orders");
        var readsAfterFirst = harness.Broker.Reads.Count;
        await harness.SenderAsync("orders");
        await harness.ListenAsync("orders");

        Assert.Equal(readsAfterFirst, harness.Broker.Reads.Count);
    }

    [Fact]
    public async Task A_check_that_failed_because_the_entity_was_missing_is_repeated_once_the_entity_exists()
    {
        await using var harness = new ServiceBusHarness();
        await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.SenderAsync("orders"));

        harness.Broker.AddQueue("orders");

        Assert.NotNull(await harness.SenderAsync("orders"));
    }
}
