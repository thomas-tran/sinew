using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace Sinew.Transport.AzureServiceBus.Tests.Emulator;

/// <summary>
/// The SDK-level facts the transport relies on, observed on the emulator without the transport in between: the exception types and
/// failure reasons it matches on. If one of these changes, a branch of the transport is reading the wrong signal. Skipped unless the
/// emulator is available.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EmulatorServiceContractTests(ServiceBusEmulatorFixture emulator)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sending_to_and_receiving_from_a_missing_entity_fail_with_entity_not_found()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var name = ServiceBusEmulatorFixture.NewName("absent");

        await using var sender = harness.Raw.CreateSender(name);
        var send = await Assert.ThrowsAsync<ServiceBusException>(async () => await sender.SendMessageAsync(new ServiceBusMessage("x"), Ct));
        await using var receiver = harness.Raw.CreateReceiver(name);
        var receive = await Assert.ThrowsAsync<ServiceBusException>(async () => await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(3), Ct));

        Assert.Equal(ServiceBusFailureReason.MessagingEntityNotFound, send.Reason);
        Assert.Equal(ServiceBusFailureReason.MessagingEntityNotFound, receive.Reason);
        Assert.False(send.IsTransient);
    }

    [Fact]
    public async Task Reading_a_missing_entity_through_the_management_api_fails_with_entity_not_found_and_exists_says_false()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var name = ServiceBusEmulatorFixture.NewName("absent");

        var queue = await Assert.ThrowsAsync<ServiceBusException>(async () => await harness.Admin.GetQueueAsync(name, Ct));
        var topic = await Assert.ThrowsAsync<ServiceBusException>(async () => await harness.Admin.GetTopicAsync(name, Ct));
        var subscription = await Assert.ThrowsAsync<ServiceBusException>(async () => await harness.Admin.GetSubscriptionAsync(EmulatorTopology.Topic, name, Ct));

        Assert.All([queue, topic, subscription], e => Assert.Equal(ServiceBusFailureReason.MessagingEntityNotFound, e.Reason));
        Assert.False((await harness.Admin.SubscriptionExistsAsync(EmulatorTopology.Topic, name, Ct)).Value);
    }

    [Fact]
    public async Task Creating_an_entity_that_exists_fails_with_entity_already_exists_for_a_queue_a_topic_and_a_subscription()
    {
        await using var harness = EmulatorHarness.Create(emulator);

        var queue = await Assert.ThrowsAsync<ServiceBusException>(async () => await harness.Admin.CreateQueueAsync(EmulatorTopology.PlainQueue, Ct));
        var topic = await Assert.ThrowsAsync<ServiceBusException>(async () => await harness.Admin.CreateTopicAsync(EmulatorTopology.Topic, Ct));
        var subscription = await Assert.ThrowsAsync<ServiceBusException>(async () =>
            await harness.Admin.CreateSubscriptionAsync(new CreateSubscriptionOptions(EmulatorTopology.Topic, EmulatorTopology.AllSubscription), Ct));

        Assert.All([queue, topic, subscription], e => Assert.Equal(ServiceBusFailureReason.MessagingEntityAlreadyExists, e.Reason));
    }

    [Fact]
    public async Task A_setting_the_emulator_refuses_comes_back_as_an_argument_exception_not_a_service_bus_exception()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var options = new CreateQueueOptions(ServiceBusEmulatorFixture.NewName("limits"))
        {
            RequiresDuplicateDetection = true,
            DuplicateDetectionHistoryTimeWindow = TimeSpan.FromMinutes(10),
        };

        var error = await Assert.ThrowsAsync<ArgumentException>(async () => await harness.Admin.CreateQueueAsync(options, Ct));

        Assert.Contains("DuplicateDetectionHistoryTimeWindow", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_message_lock_that_ran_out_fails_settlement_and_renewal_with_message_lock_lost()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = await harness.CreateQueueAsync("locks", o => o.LockDuration = TimeSpan.FromSeconds(5));
        await using var sender = harness.Raw.CreateSender(queue);
        await sender.SendMessageAsync(new ServiceBusMessage("x"), Ct);
        await using var receiver = harness.Raw.CreateReceiver(queue);
        var message = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(10), Ct);
        await Task.Delay(TimeSpan.FromSeconds(7), Ct);

        var complete = await Assert.ThrowsAsync<ServiceBusException>(async () => await receiver.CompleteMessageAsync(message!, Ct));
        var renew = await Assert.ThrowsAsync<ServiceBusException>(async () => await receiver.RenewMessageLockAsync(message!, Ct));

        Assert.Equal(ServiceBusFailureReason.MessageLockLost, complete.Reason);
        Assert.Equal(ServiceBusFailureReason.MessageLockLost, renew.Reason);
    }

    [Fact]
    public async Task A_renewed_message_lock_moves_the_locked_until_time_forward_and_lets_the_message_be_completed_later()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = await harness.CreateQueueAsync("renew", o => o.LockDuration = TimeSpan.FromSeconds(5));
        await using var sender = harness.Raw.CreateSender(queue);
        await sender.SendMessageAsync(new ServiceBusMessage("x"), Ct);
        await using var receiver = harness.Raw.CreateReceiver(queue);
        var message = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(10), Ct);
        var before = message!.LockedUntil;
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);

        await receiver.RenewMessageLockAsync(message, Ct);
        await Task.Delay(TimeSpan.FromSeconds(4), Ct);
        await receiver.CompleteMessageAsync(message, Ct);

        Assert.True(message.LockedUntil > before.AddSeconds(2), $"{before:O} then {message.LockedUntil:O}");
    }

    [Fact]
    public async Task A_session_lock_that_ran_out_fails_settlement_and_renewal_with_session_lock_lost_and_the_message_returns()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = await harness.CreateQueueAsync("session-locks", o =>
        {
            o.RequiresSession = true;
            o.LockDuration = TimeSpan.FromSeconds(5);
        });
        await using var sender = harness.Raw.CreateSender(queue);
        await sender.SendMessageAsync(new ServiceBusMessage("x") { SessionId = "k" }, Ct);
        await using var session = await harness.Raw.AcceptNextSessionAsync(queue, cancellationToken: Ct);
        var message = await session.ReceiveMessageAsync(TimeSpan.FromSeconds(10), Ct);
        await Task.Delay(TimeSpan.FromSeconds(7), Ct);

        var complete = await Assert.ThrowsAsync<ServiceBusException>(async () => await session.CompleteMessageAsync(message!, Ct));
        var renew = await Assert.ThrowsAsync<ServiceBusException>(async () => await session.RenewSessionLockAsync(Ct));
        await using var again = await harness.Raw.AcceptNextSessionAsync(queue, cancellationToken: Ct);
        var redelivered = await again.ReceiveMessageAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(ServiceBusFailureReason.SessionLockLost, complete.Reason);
        Assert.Equal(ServiceBusFailureReason.SessionLockLost, renew.Reason);
        Assert.Equal(message!.MessageId, redelivered!.MessageId);
        Assert.Equal(2, redelivered.DeliveryCount);
    }

    [Fact]
    public async Task Accepting_a_session_another_receiver_holds_fails_with_session_cannot_be_locked()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = await harness.CreateQueueAsync("session-held", o => o.RequiresSession = true);
        await using var sender = harness.Raw.CreateSender(queue);
        await sender.SendMessageAsync(new ServiceBusMessage("x") { SessionId = "k" }, Ct);
        await using var first = await harness.Raw.AcceptSessionAsync(queue, "k", cancellationToken: Ct);

        var second = await Assert.ThrowsAsync<ServiceBusException>(async () => await harness.Raw.AcceptSessionAsync(queue, "k", cancellationToken: Ct));

        Assert.Equal(ServiceBusFailureReason.SessionCannotBeLocked, second.Reason);
    }

    [Fact]
    public async Task Accepting_the_next_session_when_none_has_messages_times_out_after_the_try_timeout()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = await harness.CreateQueueAsync("session-empty", o => o.RequiresSession = true);
        await using var client = new ServiceBusClient(emulator.ConnectionString, new ServiceBusClientOptions
        {
            RetryOptions = new ServiceBusRetryOptions { TryTimeout = TimeSpan.FromSeconds(4), MaxRetries = 0 },
        });

        var error = await Assert.ThrowsAsync<ServiceBusException>(async () => await client.AcceptNextSessionAsync(queue, cancellationToken: Ct));

        Assert.Equal(ServiceBusFailureReason.ServiceTimeout, error.Reason);
    }

    [Fact]
    public async Task A_session_entity_refuses_a_message_without_a_session_id_and_a_plain_receiver_with_invalid_operation()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = await harness.CreateQueueAsync("session-misuse", o => o.RequiresSession = true);
        await using var sender = harness.Raw.CreateSender(queue);
        await using var receiver = harness.Raw.CreateReceiver(queue);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await sender.SendMessageAsync(new ServiceBusMessage("x"), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(3), Ct));
    }

    [Fact]
    public async Task A_session_receiver_on_an_entity_without_sessions_fails_with_invalid_operation()
    {
        await using var harness = EmulatorHarness.Create(emulator);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.Raw.AcceptNextSessionAsync(EmulatorTopology.PlainQueue, cancellationToken: Ct));
    }

    [Fact]
    public async Task The_service_dead_letters_at_the_maximum_delivery_count_with_a_reason_and_a_description()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = await harness.CreateQueueAsync("max-delivery", o => o.MaxDeliveryCount = 2);
        await using var sender = harness.Raw.CreateSender(queue);
        await sender.SendMessageAsync(new ServiceBusMessage("x"), Ct);
        await using var receiver = harness.Raw.CreateReceiver(queue);
        var counts = new List<int>();
        for (var i = 0; i < 3; i++)
        {
            var message = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(3), Ct);
            if (message is null)
            {
                break;
            }

            counts.Add(message.DeliveryCount);
            await receiver.AbandonMessageAsync(message, cancellationToken: Ct);
        }

        var dead = Assert.Single(await harness.DeadLettersAsync(queue));

        Assert.Equal([1, 2], counts);
        Assert.Equal("MaxDeliveryCountExceeded", dead.DeadLetterReason);
        Assert.Equal("Message could not be consumed after 2 delivery attempts.", dead.DeadLetterErrorDescription);
    }

    [Fact]
    public async Task A_dead_lettered_message_carries_the_reason_and_description_also_as_application_properties()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = await harness.CreateQueueAsync("dlq-props");
        await using var sender = harness.Raw.CreateSender(queue);
        await sender.SendMessageAsync(new ServiceBusMessage("x") { ApplicationProperties = { ["own"] = "kept" } }, Ct);
        await using var receiver = harness.Raw.CreateReceiver(queue);
        var message = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(10), Ct);
        await receiver.DeadLetterMessageAsync(message!, new Dictionary<string, object> { ["added"] = "yes" }, "why", "because", Ct);

        var dead = Assert.Single(await harness.DeadLettersAsync(queue));

        var expected = new Dictionary<string, object> { ["own"] = "kept", ["added"] = "yes", ["DeadLetterReason"] = "why", ["DeadLetterErrorDescription"] = "because" };
        Assert.Equal(expected.OrderBy(p => p.Key), dead.ApplicationProperties.OrderBy(p => p.Key));
    }

    [Fact]
    public async Task The_largest_message_is_256_KiB_counting_headers_and_a_batch_reports_that_size()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = await harness.CreateQueueAsync("limit");
        await using var sender = harness.Raw.CreateSender(queue);
        using var batch = await sender.CreateMessageBatchAsync(Ct);

        await sender.SendMessageAsync(new ServiceBusMessage(new byte[255 * 1024]), Ct);
        var tooBig = await Assert.ThrowsAsync<ServiceBusException>(async () => await sender.SendMessageAsync(new ServiceBusMessage(new byte[256 * 1024]), Ct));

        Assert.Equal(256 * 1024, batch.MaxSizeInBytes);
        Assert.Equal(ServiceBusFailureReason.MessageSizeExceeded, tooBig.Reason);
    }

    [Fact]
    public async Task Application_property_types_survive_the_round_trip()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = await harness.CreateQueueAsync("types");
        await using var sender = harness.Raw.CreateSender(queue);
        var when = new DateTimeOffset(2026, 12, 5, 10, 15, 30, 123, TimeSpan.Zero);
        await sender.SendMessageAsync(new ServiceBusMessage("x") { ApplicationProperties = { ["s"] = "text", ["i"] = 5, ["b"] = true, ["t"] = when } }, Ct);
        await using var receiver = harness.Raw.CreateReceiver(queue);

        var message = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal("text", message!.ApplicationProperties["s"]);
        Assert.Equal(5, message.ApplicationProperties["i"]);
        Assert.Equal(true, message.ApplicationProperties["b"]);
        Assert.Equal(when, Assert.IsType<DateTimeOffset>(message.ApplicationProperties["t"]));
    }

    [Fact]
    public async Task A_message_id_and_a_session_id_of_129_characters_are_refused_by_the_client_and_128_are_accepted()
    {
        await using var harness = EmulatorHarness.Create(emulator);
        var queue = await harness.CreateQueueAsync("ids", o => o.RequiresSession = true);
        await using var sender = harness.Raw.CreateSender(queue);

        await sender.SendMessageAsync(new ServiceBusMessage("x") { MessageId = new string('m', 128), SessionId = new string('s', 128) }, Ct);

        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceBusMessage("x") { MessageId = new string('m', 129) });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceBusMessage("x") { SessionId = new string('s', 129) });
    }
}
