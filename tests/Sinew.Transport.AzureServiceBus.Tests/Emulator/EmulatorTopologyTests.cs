using System;
using System.Linq;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus.Tests.Emulator;

/// <summary>
/// The existing-topology checks (SG-06) against the emulator's management API (port 5300), over entities the emulator was started with
/// from <see cref="EmulatorTopology"/> and entities the tests create. Skipped unless the emulator is available.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EmulatorTopologyTests(ServiceBusEmulatorFixture emulator)
{
    private static string Missing() => ServiceBusEmulatorFixture.NewName("absent");

    private EmulatorHarness Existing(Action<AzureServiceBusOptions> configure) =>
        EmulatorHarness.Create(emulator, o =>
        {
            o.Topology = ServiceBusTopologyMode.Existing;
            configure(o);
        });

    [Fact]
    public async Task The_management_endpoint_reports_what_the_emulator_was_started_with()
    {
        await using var harness = EmulatorHarness.Create(emulator);

        Assert.True((await harness.Admin.QueueExistsAsync(EmulatorTopology.PlainQueue, TestContext.Current.CancellationToken)).Value);
        Assert.False((await harness.Admin.QueueExistsAsync(Missing(), TestContext.Current.CancellationToken)).Value);
        Assert.True((await harness.Admin.TopicExistsAsync(EmulatorTopology.Topic, TestContext.Current.CancellationToken)).Value);
        Assert.True((await harness.Admin.SubscriptionExistsAsync(EmulatorTopology.Topic, EmulatorTopology.BillingSubscription, TestContext.Current.CancellationToken)).Value);
        var sessions = (await harness.Admin.GetQueueAsync(EmulatorTopology.SessionQueue, TestContext.Current.CancellationToken)).Value;
        Assert.True(sessions.RequiresSession);
        var dedupe = (await harness.Admin.GetQueueAsync(EmulatorTopology.DuplicateDetectionQueue, TestContext.Current.CancellationToken)).Value;
        Assert.True(dedupe.RequiresDuplicateDetection);
        Assert.Equal(EmulatorTopology.DuplicateWindow, dedupe.DuplicateDetectionHistoryTimeWindow);
        Assert.Equal(TimeSpan.FromMinutes(1), dedupe.LockDuration);
    }

    [Fact]
    public async Task Subscription_rules_from_the_configuration_are_readable_through_the_management_endpoint()
    {
        await using var harness = EmulatorHarness.Create(emulator);

        var billing = await harness.Admin.GetRulesAsync(EmulatorTopology.Topic, EmulatorTopology.BillingSubscription, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
        var placed = await harness.Admin.GetRulesAsync(EmulatorTopology.Topic, EmulatorTopology.PlacedSubscription, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
        var all = await harness.Admin.GetRulesAsync(EmulatorTopology.Topic, EmulatorTopology.AllSubscription, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(EmulatorTopology.BillingFilter, Assert.IsType<SqlRuleFilter>(Assert.Single(billing).Filter).SqlExpression);
        Assert.Equal(EmulatorTopology.PlacedSubject, Assert.IsType<CorrelationRuleFilter>(Assert.Single(placed).Filter).Subject);
        Assert.IsType<TrueRuleFilter>(Assert.Single(all).Filter);
    }

    [Fact]
    public async Task Existing_mode_accepts_a_queue_with_duplicate_detection_and_changes_nothing()
    {
        await using var harness = Existing(o =>
        {
            o.DuplicateDetectionWindow = EmulatorTopology.DuplicateWindow;
            o.Queue("orders", EmulatorTopology.DuplicateDetectionQueue);
        });

        await harness.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Existing_mode_accepts_a_session_queue_when_the_destination_asks_for_sessions()
    {
        await using var harness = Existing(o =>
        {
            o.DuplicateDetectionWindow = null;
            o.Queue("orders", EmulatorTopology.SessionQueue, requiresSession: true);
        });

        await harness.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Existing_mode_accepts_a_topic_and_each_of_its_subscriptions()
    {
        await using var harness = Existing(o =>
        {
            o.DuplicateDetectionWindow = EmulatorTopology.DuplicateWindow;
            o.Topic("events", EmulatorTopology.Topic)
                .Subscription("events", "billing-service", EmulatorTopology.BillingSubscription)
                .Subscription("events", "placed-service", EmulatorTopology.PlacedSubscription)
                .Subscription("events", "audit", EmulatorTopology.AllSubscription);
        });

        await harness.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Existing_mode_names_a_missing_queue_and_does_not_create_it()
    {
        var queue = Missing();
        await using var harness = Existing(o => o.Queue("orders", queue));

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken));

        Assert.Equal(queue, error.EntityName);
        Assert.False((await harness.Admin.QueueExistsAsync(queue, TestContext.Current.CancellationToken)).Value);
    }

    [Fact]
    public async Task Existing_mode_names_a_missing_topic_and_a_missing_subscription()
    {
        var topic = Missing();
        await using var harness = Existing(o => o.Topic("events", topic).Subscription("events", "billing"));
        var noTopic = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken));
        Assert.Equal(topic, noTopic.EntityName);

        await using var second = Existing(o => o.Topic("events", EmulatorTopology.Topic).Subscription("events", "billing", "no-such-subscription"));
        var noSubscription = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await second.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken));
        Assert.Equal(EmulatorTopology.Topic + "/no-such-subscription", noSubscription.EntityName);
    }

    [Fact]
    public async Task Existing_mode_refuses_a_session_queue_mapped_without_sessions_and_the_reverse()
    {
        await using var withoutSessions = Existing(o =>
        {
            o.DuplicateDetectionWindow = null;
            o.Queue("orders", EmulatorTopology.SessionQueue);
        });
        var requires = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await withoutSessions.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken));
        Assert.Contains("requires sessions", requires.Message, StringComparison.Ordinal);

        await using var withSessions = Existing(o =>
        {
            o.DuplicateDetectionWindow = null;
            o.Queue("orders", EmulatorTopology.PlainQueue, requiresSession: true);
        });
        var lacks = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await withSessions.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken));
        Assert.Contains("does not require sessions", lacks.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Existing_mode_refuses_a_queue_without_duplicate_detection_when_a_window_is_configured()
    {
        await using var harness = Existing(o =>
        {
            o.DuplicateDetectionWindow = EmulatorTopology.DuplicateWindow;
            o.Queue("orders", EmulatorTopology.PlainQueue);
        });

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken));

        Assert.Contains("duplicate detection off", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Existing_mode_refuses_a_duplicate_detection_window_shorter_than_the_configured_one()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = await harness.CreateQueueAsync("short-window", o =>
        {
            o.RequiresDuplicateDetection = true;
            o.DuplicateDetectionHistoryTimeWindow = TimeSpan.FromSeconds(30);
        });
        await using var checker = Existing(o =>
        {
            o.DuplicateDetectionWindow = TimeSpan.FromMinutes(2);
            o.Queue("orders", queue);
        });

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await checker.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken));

        Assert.Contains("shorter than", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Existing_mode_refuses_a_lock_duration_shorter_than_twice_the_renew_interval()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = await harness.CreateQueueAsync("short-lock", o => o.LockDuration = TimeSpan.FromSeconds(20));
        await using var checker = Existing(o =>
        {
            o.DuplicateDetectionWindow = null;
            o.Queue("orders", queue);
        });

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await checker.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken));

        Assert.Contains("lock duration", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_missing_creates_each_entity_with_the_configured_settings_and_a_second_run_changes_nothing()
    {
        var queue = ServiceBusEmulatorFixture.NewName("created-queue");
        var sessions = ServiceBusEmulatorFixture.NewName("created-sessions");
        var topic = ServiceBusEmulatorFixture.NewName("created-topic");
        void Configure(AzureServiceBusOptions o)
        {
            o.LockDuration = TimeSpan.FromSeconds(45);
            o.MaxDeliveryCount = 7;
            o.Queue("plain", queue).Queue("keyed", sessions, requiresSession: true).Topic("events", topic).Subscription("events", "billing");
        }

        await using var first = EmulatorHarness.Create(emulator, Configure, queue, sessions, topic);
        await first.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken);

        var plain = (await first.Admin.GetQueueAsync(queue, TestContext.Current.CancellationToken)).Value;
        Assert.True(plain.RequiresDuplicateDetection);
        Assert.Equal(EmulatorTopology.DuplicateWindow, plain.DuplicateDetectionHistoryTimeWindow);
        Assert.Equal(TimeSpan.FromSeconds(45), plain.LockDuration);
        Assert.Equal(7, plain.MaxDeliveryCount);
        Assert.False(plain.RequiresSession);
        Assert.True((await first.Admin.GetQueueAsync(sessions, TestContext.Current.CancellationToken)).Value.RequiresSession);
        Assert.True((await first.Admin.GetTopicAsync(topic, TestContext.Current.CancellationToken)).Value.RequiresDuplicateDetection);
        var subscription = (await first.Admin.GetSubscriptionAsync(topic, "billing", TestContext.Current.CancellationToken)).Value;
        Assert.Equal(7, subscription.MaxDeliveryCount);

        await using var second = EmulatorHarness.Create(emulator, o => { Configure(o); o.LockDuration = TimeSpan.FromMinutes(2); });
        await second.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken);
        Assert.Equal(TimeSpan.FromSeconds(45), (await second.Admin.GetQueueAsync(queue, TestContext.Current.CancellationToken)).Value.LockDuration);
    }

    [Fact]
    public async Task Two_transports_creating_the_same_missing_entities_at_once_both_succeed()
    {
        var queue = ServiceBusEmulatorFixture.NewName("raced-queue");
        var topic = ServiceBusEmulatorFixture.NewName("raced-topic");
        void Configure(AzureServiceBusOptions o) => o.Queue("plain", queue).Topic("events", topic).Subscription("events", "billing");
        await using var a = EmulatorHarness.Create(emulator, Configure, queue, topic);
        await using var b = EmulatorHarness.Create(emulator, Configure);

        await Task.WhenAll(
            a.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken).AsTask(),
            b.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken).AsTask());

        Assert.True((await a.Admin.SubscriptionExistsAsync(topic, "billing", TestContext.Current.CancellationToken)).Value);
    }

    [Fact]
    public async Task Create_missing_with_a_window_longer_than_the_emulator_allows_reports_the_rejected_setting_not_a_missing_role()
    {
        // The service accepts a duplicate detection window up to 7 days; the emulator stops at 5 minutes and answers 400. The adapter
        // used to report every management failure as a missing role, which sends the reader to the wrong place.
        await using var harness = EmulatorHarness.Create(emulator, o =>
        {
            o.DuplicateDetectionWindow = TimeSpan.FromMinutes(10);
            o.Queue("orders", ServiceBusEmulatorFixture.NewName("too-long"));
        });

        var error = await Assert.ThrowsAsync<ServiceBusTopologyException>(async () => await harness.Transport.PrepareTopologyAsync(TestContext.Current.CancellationToken));

        Assert.Contains("rejected", error.Message, StringComparison.Ordinal);
        Assert.Contains("DuplicateDetectionHistoryTimeWindow", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Data Owner", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unchecked_mode_makes_no_management_call_and_a_missing_queue_shows_at_the_first_send()
    {
        await using var harness = EmulatorHarness.Create(emulator, o => o.Topology = ServiceBusTopologyMode.ExistingUnchecked);
        var queue = Missing();
        var sender = await harness.SenderAsync(queue);

        // Opening the batch fails before any message is added, so this is not a partial send: the whole batch is to be resent.
        var error = await Assert.ThrowsAsync<ServiceBusException>(async () => await sender.SendBatchAsync(new[] { ServiceBusHarness.Envelope(ServiceBusHarness.NewId()) }, TestContext.Current.CancellationToken));

        Assert.Equal(ServiceBusFailureReason.MessagingEntityNotFound, error.Reason);
        Assert.False((await harness.Admin.QueueExistsAsync(queue, TestContext.Current.CancellationToken)).Value);
    }

    [Fact]
    public async Task A_receiver_on_a_queue_that_does_not_exist_yet_starts_and_picks_it_up_once_it_is_created()
    {
        await using var harness = EmulatorHarness.Create(emulator, o => o.Topology = ServiceBusTopologyMode.ExistingUnchecked);
        var queue = harness.NewName("late");
        var listener = await harness.ListenAsync(queue);

        await harness.Admin.CreateQueueAsync(queue, TestContext.Current.CancellationToken);
        var id = ServiceBusHarness.NewId();
        await harness.SendAsync(queue, ServiceBusHarness.Envelope(id));

        Assert.Equal(id, ServiceBusHarness.IdOf(await listener.NextAsync()));
    }
}
