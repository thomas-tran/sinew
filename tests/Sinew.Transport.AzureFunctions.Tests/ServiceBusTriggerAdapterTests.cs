using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core.Amqp;
using Azure.Messaging.ServiceBus;
using Sinew.Messaging;

namespace Sinew.Transport.AzureFunctions.Tests;

public class ServiceBusTriggerAdapterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceBusTriggerAdapter Adapter(IMeterFactory? meters = null) => new(sinks: null, meters);

    [Fact]
    public async Task A_handled_message_runs_the_handler_once_and_is_completed_through_the_actions()
    {
        var harness = new FunctionsHarness();
        var handled = new List<OrderPlaced>();
        var consumer = harness.Consumer().Handle<OrderPlaced>((m, _, _) =>
        {
            handled.Add(m);
            return default;
        });
        var message = await harness.OrderPlacedAsync();
        var actions = new FakeActions();

        await Adapter().HandleAsync(consumer, message, actions, Ct);

        Assert.Single(handled);
        Assert.Equal(["complete"], actions.Calls);
    }

    [Fact]
    public async Task A_message_whose_body_is_not_binary_is_dead_lettered_without_running_the_handler()
    {
        var harness = new FunctionsHarness();
        var consumer = harness.Consumer().Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("must not run"));
        var message = await harness.OrderPlacedAsync();
        message.GetRawAmqpMessage().Body = AmqpMessageBody.FromValue("text");
        var actions = new FakeActions();

        await Adapter().HandleAsync(consumer, message, actions, Ct);

        Assert.Equal(["dead-letter"], actions.Calls);
    }

    [Fact]
    public async Task A_message_delivered_twice_runs_the_handler_once_and_completes_both()
    {
        var harness = new FunctionsHarness();
        var runs = 0;
        var consumer = harness.Consumer().Handle<OrderPlaced>((_, _, _) =>
        {
            runs++;
            return default;
        });
        var message = await harness.OrderPlacedAsync();
        var actions = new FakeActions();

        await Adapter().HandleAsync(consumer, message, actions, Ct);
        await Adapter().HandleAsync(consumer, message, actions, Ct);

        Assert.Equal(1, runs);
        Assert.Equal(["complete", "complete"], actions.Calls);
    }

    [Fact]
    public async Task A_handler_that_throws_abandons_the_message_so_the_service_redelivers_it()
    {
        var harness = new FunctionsHarness();
        var consumer = harness.Consumer().Handle<OrderPlaced>((_, _, _) => throw new InvalidOperationException("transient"));
        var message = await harness.OrderPlacedAsync();
        var actions = new FakeActions();

        await Adapter().HandleAsync(consumer, message, actions, Ct);

        Assert.Equal(["abandon"], actions.Calls);
    }

    [Fact]
    public async Task The_delivery_count_the_failure_policy_sees_is_the_services_count()
    {
        var harness = new FunctionsHarness();
        var seen = new List<int>();
        var consumer = harness.Consumer().Handle<OrderPlaced>((_, context, _) =>
        {
            seen.Add(context.DeliveryCount);
            return default;
        });
        var message = await harness.OrderPlacedAsync(deliveryCount: 4);

        await Adapter().HandleAsync(consumer, message, new FakeActions(), Ct);

        Assert.Equal([4], seen);
    }

    [Fact]
    public async Task A_message_the_consumer_rejects_is_dead_lettered_with_the_reason_and_the_description()
    {
        var harness = new FunctionsHarness();
        var consumer = harness.Consumer();
        var message = await harness.OrderPlacedAsync();
        var actions = new FakeActions();

        await Adapter().HandleAsync(consumer, message, actions, Ct);

        Assert.Equal(["dead-letter"], actions.Calls);
        var deadLetter = Assert.Single(actions.DeadLetters);
        Assert.Equal(RejectReason.NoHandler, deadLetter.Reason);
        Assert.Contains("OrderPlaced", deadLetter.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Settlement_properties_of_the_decision_reach_the_dead_letter_record()
    {
        var sink = new ScriptedSink(SettlementDecision.Reject("poison", "bad currency", new Dictionary<string, string> { ["field"] = "currency" }));
        var message = await new FunctionsHarness().OrderPlacedAsync();
        var actions = new FakeActions();

        await Adapter().HandleAsync(sink, message, actions, Ct);

        var deadLetter = Assert.Single(actions.DeadLetters);
        Assert.Equal("poison", deadLetter.Reason);
        Assert.Equal("bad currency", deadLetter.Description);
        Assert.Equal("currency", deadLetter.Properties!["field"]);
    }

    [Fact]
    public async Task A_retry_with_a_delay_abandons_at_once_because_a_trigger_cannot_delay_redelivery()
    {
        var sink = new ScriptedSink(SettlementDecision.RetryLater(TimeSpan.FromMinutes(5)));
        var message = await new FunctionsHarness().OrderPlacedAsync();
        var actions = new FakeActions();

        await Adapter().HandleAsync(sink, message, actions, Ct);

        Assert.Equal(["abandon"], actions.Calls);
    }

    [Fact]
    public async Task The_pipeline_runs_once_per_invocation_and_no_receiver_is_created()
    {
        var sink = new ScriptedSink(SettlementDecision.Complete);
        var message = await new FunctionsHarness().OrderPlacedAsync();

        await Adapter().HandleAsync(sink, message, new FakeActions(), Ct);

        Assert.Equal(1, sink.Calls);
    }

    [Fact]
    public async Task The_envelope_carries_the_native_fields_headers_and_a_handle_to_renew_the_lock()
    {
        var sink = new ScriptedSink(SettlementDecision.Complete);
        var harness = new FunctionsHarness();
        var message = await harness.OrderPlacedAsync(messageId: "native-1");
        var actions = new FakeActions();

        await Adapter().HandleAsync(sink, message, actions, Ct);

        var envelope = Assert.Single(sink.Envelopes);
        Assert.Equal("native-1", envelope.NativeMessageId);
        Assert.Equal(1, envelope.DeliveryCount);
        Assert.Equal(message.Body.ToArray(), envelope.Payload.ToArray());
        Assert.Contains(envelope.Headers.Keys, key => key.StartsWith("ce_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_hook_that_renews_the_lease_renews_the_message_lock_through_the_actions()
    {
        var sink = new ScriptedSink(SettlementDecision.Complete, async envelope => await envelope.Received.RenewLeaseAsync(CancellationToken.None));
        var message = await new FunctionsHarness().OrderPlacedAsync();
        var actions = new FakeActions();

        await Adapter().HandleAsync(sink, message, actions, Ct);

        Assert.Equal(1, actions.Renewals);
    }

    [Fact]
    public async Task A_lost_lock_when_settling_is_counted_and_does_not_fail_the_invocation()
    {
        using var meters = new TestMeterFactory();
        using var measure = new Measurements(meters);
        var sink = new ScriptedSink(SettlementDecision.Complete);
        var message = await new FunctionsHarness().OrderPlacedAsync();
        var actions = new FakeActions
        {
            FailNextSettlement = new ServiceBusException("lock lost", ServiceBusFailureReason.MessageLockLost),
        };

        await Adapter(meters).HandleAsync(sink, message, actions, Ct);

        Assert.Equal(1, measure.Sum("sinew.consumer.lease.lost"));
    }

    [Fact]
    public async Task Any_other_settlement_failure_fails_the_invocation_so_the_host_sees_it()
    {
        var sink = new ScriptedSink(SettlementDecision.Complete);
        var message = await new FunctionsHarness().OrderPlacedAsync();
        var actions = new FakeActions { FailNextSettlement = new ServiceBusException("busy", ServiceBusFailureReason.ServiceBusy) };

        await Assert.ThrowsAsync<ServiceBusException>(async () => await Adapter().HandleAsync(sink, message, actions, Ct));
    }

    [Fact]
    public async Task A_cancelled_invocation_settles_nothing_so_the_lock_runs_out_and_the_message_returns()
    {
        var sink = new ScriptedSink(SettlementDecision.Complete, _ => throw new OperationCanceledException());
        var message = await new FunctionsHarness().OrderPlacedAsync();
        var actions = new FakeActions();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Adapter().HandleAsync(sink, message, actions, cancelled.Token));

        Assert.Empty(actions.Calls);
    }

    [Fact]
    public async Task A_decision_that_defers_settlement_is_refused_because_the_invocation_ends_with_the_call()
    {
        var sink = new ScriptedSink(SettlementDecision.Deferred);
        var message = await new FunctionsHarness().OrderPlacedAsync();
        var actions = new FakeActions();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Adapter().HandleAsync(sink, message, actions, Ct));

        Assert.Contains("Deferred", failure.Message, StringComparison.Ordinal);
        Assert.Empty(actions.Calls);
    }

    [Fact]
    public async Task The_host_may_settle_a_message_itself_when_the_sink_asked_to_and_a_second_settlement_is_refused()
    {
        var sink = new ScriptedSink(SettlementDecision.Complete, async envelope =>
        {
            await envelope.Received.CompleteAsync(CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await envelope.Received.CompleteAsync(CancellationToken.None));
        });
        var message = await new FunctionsHarness().OrderPlacedAsync();
        var actions = new FakeActions();

        await Adapter().HandleAsync(sink, message, actions, Ct);

        Assert.Equal(["complete"], actions.Calls);
    }

    [Fact]
    public async Task Arguments_are_checked()
    {
        var adapter = Adapter();
        var message = await new FunctionsHarness().OrderPlacedAsync();

        await Assert.ThrowsAsync<ArgumentNullException>(async () => await adapter.HandleAsync((IMessageSink)null!, message, new FakeActions(), Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await adapter.HandleAsync(new ScriptedSink(SettlementDecision.Complete), null!, new FakeActions(), Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await adapter.HandleAsync(new ScriptedSink(SettlementDecision.Complete), message, null!, Ct));
    }

    private sealed class ScriptedSink(SettlementDecision decision, Func<IncomingEnvelope, Task>? during = null) : IMessageSink
    {
        public int Calls { get; private set; }

        public List<IncomingEnvelope> Envelopes { get; } = [];

        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            Calls++;
            Envelopes.Add(envelope);
            if (during is not null)
            {
                await during(envelope);
            }

            return decision;
        }
    }
}
