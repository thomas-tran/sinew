using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Sinew.Messaging;
using Sinew.Transport.AzureServiceBus.Tests.Fakes;

namespace Sinew.Interop.Tests;

// SYNTHETIC. Invented partner messages, a fake Service Bus namespace. These tests join the Sinew consumer to the real Service Bus
// receiver and read what the namespace holds afterwards. Most of them characterise behaviour built in tiers 1.7 and 1.8 (ADR M10, M12);
// they are here because the acceptance brief asks for the contract to be shown end to end, not because a new behaviour needed them.

/// <summary>The dead-letter contract and the "complete last" ordering, observed at the broker.</summary>
public sealed class BrokerSettlementTests
{
    private const string SecretMarker = "SECRET-PAYLOAD-MARKER";

    private static ServiceBusMessage PartnerMessage(string id, string type, string body = "{\"orderNumber\":\"SO-1\",\"carrier\":\"DHL\"}") => new(body)
    {
        MessageId = id,
        Subject = type,
        ContentType = "application/json",
        ApplicationProperties = { ["MessageType"] = type, ["Timestamp"] = "2026-12-05T11:30:00.000Z", ["Producer"] = "fulfilment-erp", ["OrderNumber"] = "SO-1" },
    };

    private static FakeStored Only(FakeEntity entity) => Assert.Single(entity.Snapshot());

    private static async Task<(ServiceBusWorld World, SignallingSink Sink)> StartAsync(Func<ServiceBusWorld, MessageConsumer> build)
    {
        var world = new ServiceBusWorld();
        var sink = new SignallingSink(build(world));
        await world.ListenAsync(ServiceBusWorld.FulfilmentQueue, "orders-service", sink);
        return (world, sink);
    }

    [Fact]
    public async Task SYNTHETIC_an_unregistered_contract_is_dead_lettered_with_the_reason_and_the_name_but_never_the_payload()
    {
        var (world, sink) = await StartAsync(w => w.Consumer().Handle<ShipmentDispatched>((_, _, _) => default));
        await using var _ = world;

        await world.PartnerPublishesAsync(PartnerMessage("FUL-9", "Fulfilment.SomethingNew", "{\"note\":\"" + SecretMarker + "\"}"));
        await sink.NextDecisionAsync();
        await Eventually.UntilAsync(() => world.Fulfilment.DeadLetters().Length == 1);

        var dead = Only(world.Fulfilment);
        Assert.Equal(FakeState.DeadLettered, dead.State);
        Assert.Equal(RejectReason.UnknownContract, dead.DeadLetterReason);
        Assert.Contains("Fulfilment.SomethingNew", dead.DeadLetterDescription, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretMarker, dead.DeadLetterDescription ?? string.Empty, StringComparison.Ordinal);
        Assert.All(dead.DeadLetterProperties.Values, value => Assert.DoesNotContain(SecretMarker, value.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task SYNTHETIC_a_registered_contract_with_no_handler_is_dead_lettered_as_no_handler()
    {
        var (world, sink) = await StartAsync(w => w.Consumer());
        await using var _ = world;

        await world.PartnerPublishesAsync(PartnerMessage("FUL-10", "Fulfilment.ShipmentDispatched"));
        await sink.NextDecisionAsync();
        await Eventually.UntilAsync(() => world.Fulfilment.DeadLetters().Length == 1);

        Assert.Equal(RejectReason.NoHandler, Only(world.Fulfilment).DeadLetterReason);
    }

    [Fact]
    public async Task SYNTHETIC_a_handler_that_refuses_for_good_dead_letters_with_its_reason_description_and_the_exception_type_only()
    {
        var (world, sink) = await StartAsync(w => w.Consumer().Handle<ShipmentDispatched>((_, _, _) =>
            throw new RejectMessageException("unknown-carrier", "Carrier is not one this service ships with.")));
        await using var _ = world;

        await world.PartnerPublishesAsync(PartnerMessage("FUL-11", "Fulfilment.ShipmentDispatched"));
        await sink.NextDecisionAsync();
        await Eventually.UntilAsync(() => world.Fulfilment.DeadLetters().Length == 1);

        var dead = Only(world.Fulfilment);
        Assert.Equal("unknown-carrier", dead.DeadLetterReason);
        Assert.Equal("Carrier is not one this service ships with.", dead.DeadLetterDescription);
        Assert.Equal(typeof(RejectMessageException).FullName, dead.DeadLetterProperties["exception.type"]);
        Assert.Single(dead.DeadLetterProperties);
    }

    [Fact]
    public async Task SYNTHETIC_a_message_that_keeps_failing_is_dead_lettered_as_retries_exhausted_without_the_exception_message()
    {
        var (world, sink) = await StartAsync(w => w.Consumer(o =>
            o.FailurePolicy = FailurePolicies.ExponentialRetry(maxAttempts: 2, baseDelay: TimeSpan.FromMilliseconds(5), maxDelay: TimeSpan.FromMilliseconds(5)))
            .Handle<ShipmentDispatched>((_, _, _) => throw new InvalidOperationException(SecretMarker)));
        await using var _ = world;

        await world.PartnerPublishesAsync(PartnerMessage("FUL-12", "Fulfilment.ShipmentDispatched"));
        await sink.NextDecisionAsync();
        await sink.NextDecisionAsync();
        await Eventually.UntilAsync(() => world.Fulfilment.DeadLetters().Length == 1);

        var dead = Assert.Single(world.Fulfilment.DeadLetters());
        Assert.Equal(RejectReason.RetriesExhausted, dead.DeadLetterReason);
        Assert.Equal(typeof(InvalidOperationException).FullName, dead.DeadLetterProperties["exception.type"]);
        Assert.DoesNotContain(SecretMarker, dead.DeadLetterDescription ?? string.Empty, StringComparison.Ordinal);
        Assert.All(dead.DeadLetterProperties.Values, value => Assert.DoesNotContain(SecretMarker, value.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task SYNTHETIC_a_message_that_cannot_be_read_as_a_sinew_message_is_dead_lettered_as_an_invalid_envelope()
    {
        var (world, sink) = await StartAsync(w => w.Consumer().Handle<ShipmentDispatched>((_, _, _) => default));
        await using var _ = world;
        var message = PartnerMessage("FUL-13", "Fulfilment.ShipmentDispatched");
        message.ApplicationProperties["Timestamp"] = "yesterday";

        await world.PartnerPublishesAsync(message);
        await sink.NextDecisionAsync();
        await Eventually.UntilAsync(() => world.Fulfilment.DeadLetters().Length == 1);

        Assert.Equal(RejectReason.InvalidEnvelope, Only(world.Fulfilment).DeadLetterReason);
    }

    [Fact]
    public async Task SYNTHETIC_on_success_the_handler_then_on_succeeded_run_while_the_message_is_still_locked_and_it_is_completed_after()
    {
        var log = new List<string>();
        FakeState? stateInHook = null;
        var (world, sink) = await StartAsync(w => w.Consumer(o => o.OnSucceeded = (context, _) =>
        {
            log.Add("on-succeeded");
            stateInHook = Only(w.Fulfilment).State;
            return default;
        }).Handle<ShipmentDispatched>((_, _, _) =>
        {
            log.Add("handler");
            return default;
        }));
        await using var _ = world;

        await world.PartnerPublishesAsync(PartnerMessage("FUL-20", "Fulfilment.ShipmentDispatched"));
        await sink.NextDecisionAsync();
        await Eventually.UntilAsync(() => Only(world.Fulfilment).State == FakeState.Completed);

        Assert.Equal(["handler", "on-succeeded"], log);
        // Locked, not completed: the broker was told only after the hook returned.
        Assert.Equal(FakeState.Locked, stateInHook);
    }

    [Fact]
    public async Task SYNTHETIC_nothing_runs_after_the_message_is_settled()
    {
        var calls = 0;
        var (world, sink) = await StartAsync(w => w.Consumer(o =>
        {
            o.OnSucceeded = (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return default;
            };
            o.OnFailed = (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return default;
            };
        }).Handle<ShipmentDispatched>((_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return default;
        }));

        await world.PartnerPublishesAsync(PartnerMessage("FUL-21", "Fulfilment.ShipmentDispatched"));
        await sink.NextDecisionAsync();
        await Eventually.UntilAsync(() => Only(world.Fulfilment).State == FakeState.Completed);
        var atSettlement = Volatile.Read(ref calls);
        // Disposing drains the receiver. Any user code the pipeline ran late would have run by now.
        await world.DisposeAsync();

        Assert.Equal(2, atSettlement);
        Assert.Equal(atSettlement, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task SYNTHETIC_a_failing_on_succeeded_leaves_the_message_unsettled_until_the_retry_and_the_retry_completes_it()
    {
        var log = new List<string>();
        var states = new List<FakeState>();
        var failures = 0;
        var (world, sink) = await StartAsync(w => w.Consumer(o =>
        {
            o.FailurePolicy = FailurePolicies.BrokerManaged;
            o.OnSucceeded = (context, _) =>
            {
                log.Add("on-succeeded delivery " + context.DeliveryCount + " duplicate=" + context.IsDuplicate);
                states.Add(Only(w.Fulfilment).State);
                return Interlocked.Increment(ref failures) == 1 ? throw new InvalidOperationException("downstream call failed") : default;
            };
        }).Handle<ShipmentDispatched>((_, _, _) =>
        {
            log.Add("handler");
            return default;
        }));
        await using var _ = world;

        await world.PartnerPublishesAsync(PartnerMessage("FUL-22", "Fulfilment.ShipmentDispatched"));
        await sink.NextDecisionAsync();
        await sink.NextDecisionAsync();
        await Eventually.UntilAsync(() => Only(world.Fulfilment).State == FakeState.Completed);

        // The handler ran once (the inbox absorbed the redelivery); the hook ran on both deliveries and the broker was told "done" only after the second.
        Assert.Equal(["handler", "on-succeeded delivery 1 duplicate=False", "on-succeeded delivery 2 duplicate=True"], log);
        Assert.Equal([FakeState.Locked, FakeState.Locked], states);
    }

    [Fact]
    public async Task SYNTHETIC_on_failed_runs_before_the_message_is_dead_lettered()
    {
        FakeState? stateInHook = null;
        string? reasonInHook = null;
        var (world, sink) = await StartAsync(w => w.Consumer(o => o.OnFailed = (context, _) =>
        {
            stateInHook = Only(w.Fulfilment).State;
            reasonInHook = context.Decision.Reason;
            return default;
        }));
        await using var _ = world;

        await world.PartnerPublishesAsync(PartnerMessage("FUL-23", "Fulfilment.SomethingNew"));
        await sink.NextDecisionAsync();
        await Eventually.UntilAsync(() => world.Fulfilment.DeadLetters().Length == 1);

        Assert.Equal(FakeState.Locked, stateInHook);
        Assert.Equal(RejectReason.UnknownContract, reasonInHook);
    }
}
