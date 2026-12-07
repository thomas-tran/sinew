using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus.Tests.Emulator;

/// <summary>
/// What the transport does over the emulator for the behaviours the fake models: duplicate detection, dead-lettering, scheduling and
/// delayed retry, lock renewal, delivery count, message size. Each test names the behaviour it pins. Skipped unless the emulator is
/// available. A pass is evidence about the emulator, not about the service.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EmulatorBehaviourTests(ServiceBusEmulatorFixture emulator)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string[] Ids(ServiceBusHarness.Listener listener) => listener.Ids;

    private static ValueTask<SettlementDecision> Decide(SettlementDecision decision) => new(decision);

    [Fact]
    public async Task A_second_send_with_the_same_message_id_is_dropped_by_the_queue_inside_the_window()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = harness.NewName("dedupe");
        var id = ServiceBusHarness.NewId();
        var sentinel = ServiceBusHarness.NewId();
        await harness.SendAsync(queue, ServiceBusHarness.Envelope(id));
        await harness.SendAsync(queue, ServiceBusHarness.Envelope(id));
        await harness.SendAsync(queue, ServiceBusHarness.Envelope(sentinel));

        var listener = await harness.ListenAsync(queue);
        await listener.NextAsync(2);

        Assert.Equal([id, sentinel], Ids(listener));
        Assert.False(await listener.ReceivesWithinAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task A_resend_after_the_first_copy_was_completed_is_still_dropped_inside_the_window()
    {
        // This is why a delayed retry sends its copy under a new message ID: the old ID would be dropped even after completion.
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = harness.NewName("dedupe");
        var id = ServiceBusHarness.NewId();
        var sentinel = ServiceBusHarness.NewId();
        var listener = await harness.ListenAsync(queue);
        await harness.SendAsync(queue, ServiceBusHarness.Envelope(id));
        await listener.NextAsync();

        await harness.SendAsync(queue, ServiceBusHarness.Envelope(id));
        await harness.SendAsync(queue, ServiceBusHarness.Envelope(sentinel));
        await listener.NextAsync();

        Assert.Equal([id, sentinel], Ids(listener));
    }

    [Fact]
    public async Task Duplicate_detection_on_a_topic_drops_the_second_send_for_every_subscription()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var topic = await harness.CreateTopicAsync("dedupe-topic", ("one", null), ("two", null));
        await using var sender = harness.Raw.CreateSender(topic);
        var id = ServiceBusHarness.NewId();

        await sender.SendMessageAsync(new ServiceBusMessage("x") { MessageId = id }, Ct);
        await sender.SendMessageAsync(new ServiceBusMessage("x") { MessageId = id }, Ct);

        Assert.Equal([id], EmulatorHarness.Ids(await harness.DrainSubscriptionAsync(topic, "one")));
        Assert.Equal([id], EmulatorHarness.Ids(await harness.DrainSubscriptionAsync(topic, "two")));
    }

    [Fact]
    public async Task A_message_id_may_be_sent_again_once_the_duplicate_window_has_passed()
    {
        // The shortest window the SDK accepts is 20 seconds, so this test waits 25. It is the one slow case in this class.
        await using var harness = EmulatorHarness.Create(emulator, o => o.DuplicateDetectionWindow = TimeSpan.FromSeconds(20));
        var queue = harness.NewName("window");
        await harness.Admin.CreateQueueAsync(new CreateQueueOptions(queue) { RequiresDuplicateDetection = true, DuplicateDetectionHistoryTimeWindow = TimeSpan.FromSeconds(20) }, Ct);
        var id = ServiceBusHarness.NewId();
        await harness.SendAsync(queue, ServiceBusHarness.Envelope(id));
        await Task.Delay(TimeSpan.FromSeconds(25), Ct);

        await harness.SendAsync(queue, ServiceBusHarness.Envelope(id));
        var listener = await harness.ListenAsync(queue);

        await listener.NextAsync(2);
        Assert.Equal([id, id], Ids(listener));
    }

    [Fact]
    public async Task Reject_dead_letters_with_the_reason_description_and_properties_the_decision_carries()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = harness.NewName("reject");
        var details = new Dictionary<string, string> { ["exception"] = "InvalidOperationException", ["contract"] = "orders.order-placed" };
        var listener = await harness.ListenAsync(queue, (_, _) => Decide(SettlementDecision.Reject("UnknownContract", "no handler for orders.order-placed v1", details)));
        var id = ServiceBusHarness.NewId();
        await harness.SendAsync(queue, ServiceBusHarness.Envelope(id, [9, 8, 7]));
        await listener.NextAsync();

        var dead = Assert.Single(await harness.DeadLettersAsync(queue));

        Assert.Equal(id, dead.MessageId);
        Assert.Equal("UnknownContract", dead.DeadLetterReason);
        Assert.Equal("no handler for orders.order-placed v1", dead.DeadLetterErrorDescription);
        Assert.Equal("InvalidOperationException", dead.ApplicationProperties["exception"]);
        Assert.Equal("orders.order-placed", dead.ApplicationProperties["contract"]);
        Assert.Equal(new byte[] { 9, 8, 7 }, dead.Body.ToArray());
    }

    [Fact]
    public async Task A_message_that_keeps_failing_is_dead_lettered_by_the_service_at_the_maximum_delivery_count()
    {
        await using var harness = EmulatorHarness.Create(emulator, o => o.MaxDeliveryCount = 3);
        var queue = harness.NewName("poison");
        var listener = await harness.ListenAsync(queue, (_, _) => throw new InvalidOperationException("handler failed"));
        var id = ServiceBusHarness.NewId();
        await harness.SendAsync(queue, ServiceBusHarness.Envelope(id));

        var dead = Assert.Single(await harness.DeadLettersAsync(queue, wait: TimeSpan.FromSeconds(20)));

        Assert.Equal(id, dead.MessageId);
        Assert.Equal("MaxDeliveryCountExceeded", dead.DeadLetterReason);
        Assert.Equal([1, 2, 3], listener.Deliveries.Select(d => d.DeliveryCount));
    }

    [Fact]
    public async Task A_message_with_a_future_delivery_time_is_held_back_and_then_delivered()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = harness.NewName("scheduled");
        var listener = await harness.ListenAsync(queue);
        var id = ServiceBusHarness.NewId();
        // Creating the sender creates the queue, which can take seconds on the emulator: do it first so that time is not part of the delay.
        var sender = await harness.SenderAsync(queue);
        var sent = Stopwatch.StartNew();
        await sender.SendBatchAsync(new[] { ServiceBusHarness.Envelope(id, deliverAt: DateTimeOffset.UtcNow.AddSeconds(6)) }, CancellationToken.None);

        Assert.False(await listener.ReceivesWithinAsync(TimeSpan.FromSeconds(3)));
        var delivered = await listener.NextAsync();

        Assert.Equal(id, ServiceBusHarness.IdOf(delivered));
        Assert.True(sent.Elapsed >= TimeSpan.FromSeconds(4), $"delivered after {sent.Elapsed}");
    }

    [Fact]
    public async Task A_delayed_retry_on_a_queue_comes_back_after_the_delay_with_the_first_native_id_and_a_higher_delivery_count()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = harness.NewName("retry");
        var listener = await harness.ListenAsync(queue, (env, _) => Decide(
            env.DeliveryCount == 1 ? SettlementDecision.RetryLater(TimeSpan.FromSeconds(3)) : SettlementDecision.Complete));
        var id = ServiceBusHarness.NewId();
        await harness.SendAsync(queue, ServiceBusHarness.Envelope(id));

        var first = await listener.NextAsync();
        var waited = Stopwatch.StartNew();
        var second = await listener.NextAsync();

        Assert.True(waited.Elapsed >= TimeSpan.FromSeconds(2), $"redelivered after {waited.Elapsed}");
        Assert.Equal(id, ServiceBusHarness.IdOf(second));
        Assert.Equal(first.NativeMessageId, second.NativeMessageId);
        Assert.Equal(2, second.DeliveryCount);
    }

    [Fact]
    public async Task A_delayed_retry_on_a_subscription_is_held_under_its_lock_and_redelivered_after_the_delay()
    {
        await using var setup = EmulatorHarness.Create(emulator);
        var topic = await setup.CreateTopicAsync("retry-topic", ("billing", null));
        await using var other = EmulatorHarness.Create(emulator, o => o.Topic("events", topic));
        var listener = await other.ListenAsync("events", (env, _) => Decide(
            env.DeliveryCount == 1 ? SettlementDecision.RetryLater(TimeSpan.FromSeconds(2)) : SettlementDecision.Complete), consumer: "billing");
        var id = ServiceBusHarness.NewId();
        await other.SendAsync("events", ServiceBusHarness.Envelope(id));

        await listener.NextAsync();
        var waited = Stopwatch.StartNew();
        var second = await listener.NextAsync();

        Assert.True(waited.Elapsed >= TimeSpan.FromSeconds(1.5), $"redelivered after {waited.Elapsed}");
        Assert.Equal(2, second.DeliveryCount);
        Assert.Equal(id, ServiceBusHarness.IdOf(second));
    }

    [Fact]
    public async Task A_handler_longer_than_the_lock_keeps_the_message_because_the_lock_is_renewed()
    {
        await using var harness = EmulatorHarness.Create(emulator, o =>
        {
            o.LockDuration = TimeSpan.FromSeconds(6);
            o.LockRenewInterval = TimeSpan.FromSeconds(2);
        });
        var queue = harness.NewName("renew");
        var id = ServiceBusHarness.NewId();
        var sentinel = ServiceBusHarness.NewId();
        var listener = await harness.ListenAsync(queue, async (env, ct) =>
        {
            if (ServiceBusHarness.IdOf(env) == id)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
            }

            return SettlementDecision.Complete;
        });
        await harness.SendAsync(queue, ServiceBusHarness.Envelope(id));
        await listener.NextAsync();
        await Task.Delay(TimeSpan.FromSeconds(16), Ct);

        await harness.SendAsync(queue, ServiceBusHarness.Envelope(sentinel));
        await listener.NextAsync();

        Assert.Equal([id, sentinel], Ids(listener));
        Assert.False(await listener.ReceivesWithinAsync(TimeSpan.FromSeconds(2)));
        Assert.Empty(await harness.DeadLettersAsync(queue, wait: TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task A_payload_below_the_limit_arrives_unchanged_and_one_at_the_limit_is_refused_naming_the_size()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = harness.NewName("size");
        var payload = new byte[200 * 1024];
        Random.Shared.NextBytes(payload);
        var id = ServiceBusHarness.NewId();
        var listener = await harness.ListenAsync(queue);
        await harness.SendAsync(queue, ServiceBusHarness.Envelope(id, payload));
        var received = await listener.NextAsync();

        var sender = await harness.SenderAsync(queue);
        var refused = await Assert.ThrowsAsync<SendBatchException>(async () =>
            await sender.SendBatchAsync(new[] { ServiceBusHarness.Envelope(ServiceBusHarness.NewId(), new byte[256 * 1024]) }, Ct));

        Assert.Equal(payload, received.Payload.ToArray());
        Assert.Contains("does not fit", refused.InnerException!.Message, StringComparison.Ordinal);
        Assert.Equal([0], refused.FailedIndexes);
    }

    [Fact]
    public async Task A_batch_that_does_not_fit_in_one_service_bus_batch_is_split_and_arrives_in_order()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = harness.NewName("split");
        var ids = Enumerable.Range(0, 12).Select(_ => ServiceBusHarness.NewId()).ToArray();
        var listener = await harness.ListenAsync(queue);

        // Twelve 40 KiB messages are about 480 KiB, so the transport needs at least two batches of at most 256 KiB.
        await harness.SendAsync(queue, ids.Select(id => ServiceBusHarness.Envelope(id, new byte[40 * 1024])).ToArray());
        await listener.NextAsync(ids.Length);

        Assert.Equal(ids, Ids(listener));
    }

    [Fact]
    public async Task Headers_subject_and_correlation_id_arrive_as_sent()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = harness.NewName("mapping");
        var listener = await harness.ListenAsync(queue);
        var id = ServiceBusHarness.NewId();

        await harness.SendAsync(queue, ServiceBusHarness.Envelope(id, subject: "orders.order-placed", correlationId: "corr-1"));
        var received = await listener.NextAsync();

        Assert.Equal("orders.order-placed", received.NativeSubject);
        Assert.Equal("corr-1", received.NativeCorrelationId);
        Assert.Equal(id, received.NativeMessageId);
    }
}
