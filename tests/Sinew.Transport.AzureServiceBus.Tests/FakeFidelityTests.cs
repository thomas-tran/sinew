using System;
using System.Linq;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Sinew.Messaging;
using Sinew.Transport.AzureServiceBus.Tests.Fakes;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>
/// Holds the fake namespace to behaviour that was observed on the Service Bus emulator (see <c>Emulator/EmulatorServiceContractTests</c>
/// and <c>Emulator/EmulatorBehaviourTests</c>, which pin the same facts against the real clients). These run without Docker. The
/// emulator is not the service, so a fact here is "the emulator does this", never "the service does this".
/// </summary>
public sealed class FakeFidelityTests
{
    [Fact]
    public async Task Opening_a_batch_for_a_missing_entity_fails_with_entity_not_found_and_is_not_wrapped_as_a_partial_send()
    {
        // On the emulator the batch is created over the sender's link, which does not open for a missing entity, so the failure comes
        // before any message is added. The sender documents that failure as "nothing sent: resend the whole batch".
        await using var harness = new ServiceBusHarness(o => o.Topology = ServiceBusTopologyMode.ExistingUnchecked);
        var sender = await harness.SenderAsync("absent");

        var error = await Assert.ThrowsAsync<ServiceBusException>(async () =>
            await sender.SendBatchAsync(new[] { ServiceBusHarness.Envelope(ServiceBusHarness.NewId()) }, TestContext.Current.CancellationToken));

        Assert.Equal(ServiceBusFailureReason.MessagingEntityNotFound, error.Reason);
    }

    [Fact]
    public async Task A_plain_receiver_on_an_entity_with_sessions_fails_with_invalid_operation()
    {
        await using var harness = new ServiceBusHarness();
        harness.Broker.AddQueue("keyed", requiresSession: true);
        await using var receiver = harness.Client.CreateReceiver("keyed", new ServiceBusReceiverOptions());

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await receiver.ReceiveMessagesAsync(1, TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_session_receiver_on_an_entity_without_sessions_fails_with_invalid_operation()
    {
        await using var harness = new ServiceBusHarness();
        harness.Broker.AddQueue("plain");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await harness.Client.AcceptNextSessionAsync("plain", new ServiceBusSessionReceiverOptions(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_dead_letter_at_the_maximum_delivery_count_carries_the_services_reason_and_description()
    {
        await using var harness = new ServiceBusHarness();
        var queue = harness.Broker.AddQueue("orders");
        queue.MaxDeliveryCount = 2;
        queue.Add(new ServiceBusMessage("x") { MessageId = "m" }, null);
        await using var receiver = harness.Client.CreateReceiver("orders", new ServiceBusReceiverOptions());
        for (var i = 0; i < 3; i++)
        {
            foreach (var message in await receiver.ReceiveMessagesAsync(1, TimeSpan.FromMilliseconds(20), TestContext.Current.CancellationToken))
            {
                await receiver.AbandonMessageAsync(message, cancellationToken: TestContext.Current.CancellationToken);
            }
        }

        var dead = Assert.Single(queue.DeadLetters());

        Assert.Equal("MaxDeliveryCountExceeded", dead.DeadLetterReason);
        Assert.Equal("Message could not be consumed after 2 delivery attempts.", dead.DeadLetterDescription);
    }

    [Fact]
    public async Task A_resend_of_a_completed_message_id_is_still_dropped_inside_the_duplicate_window()
    {
        await using var harness = new ServiceBusHarness(o => o.DuplicateDetectionWindow = TimeSpan.FromMinutes(5));
        harness.Broker.AddQueue("orders", duplicateWindow: TimeSpan.FromMinutes(5));
        var id = ServiceBusHarness.NewId();
        var listener = await harness.ListenAsync("orders");
        await harness.SendAsync("orders", ServiceBusHarness.Envelope(id));
        await listener.NextAsync();

        await harness.SendAsync("orders", ServiceBusHarness.Envelope(id));

        Assert.False(await listener.ReceivesWithinAsync(TimeSpan.FromMilliseconds(200)));
        Assert.Equal([id], listener.Ids);
    }

    [Fact]
    public async Task A_message_of_255_KiB_is_accepted_and_one_of_256_KiB_is_refused_because_headers_count()
    {
        await using var harness = new ServiceBusHarness();
        var queue = harness.Broker.AddQueue("orders");
        await using var sender = harness.Client.CreateSender("orders");

        await sender.SendMessageAsync(new ServiceBusMessage(new byte[255 * 1024]), TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<ServiceBusException>(async () =>
            await sender.SendMessageAsync(new ServiceBusMessage(new byte[256 * 1024]), TestContext.Current.CancellationToken));

        Assert.Equal(ServiceBusFailureReason.MessageSizeExceeded, error.Reason);
        Assert.Single(queue.Pending());
    }
}
