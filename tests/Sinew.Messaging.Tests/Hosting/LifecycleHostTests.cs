using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>The consumer lifecycle as a service sees it: subscription options, hosted receivers, the in-memory broker's recorded settlements.</summary>
public class LifecycleHostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OutgoingEnvelope Incoming(MessageSerializer serializer, ShipmentBooked evt)
    {
        var message = serializer.Serialize(evt);
        return new OutgoingEnvelope(
            message.Header.Id, message.Header.Contract.Name, message.Header.Source, null, null, null, null, null,
            message.Header.ContentType, CloudEventsHeaders.Write(message.Header), message.Payload);
    }

    private static async Task SendAsync(HostedApp app, SharedInfrastructure shared, params OutgoingEnvelope[] envelopes)
    {
        var sender = await shared.Broker.CreateSenderAsync(new RouteDescriptor { Route = "shipping", Destination = "shipping" }, Ct);
        await sender.SendBatchAsync(envelopes, Ct);
    }

    [Fact]
    public async Task A_storeless_subscription_handles_the_event_with_no_transaction_in_the_scope()
    {
        await using var shared = new SharedInfrastructure();
        await using var storeless = HostedApp.Create(shared, m => m.Subscribe("shipping", "shipping-consumer", o => o.UseMessageStore = false), subscribe: false);
        await storeless.StartAsync(Ct);
        var orderId = Guid.NewGuid();

        await SendAsync(storeless, shared, Incoming(storeless.Services.GetRequiredService<MessageSerializer>(), new ShipmentBooked(orderId, "post")));
        await shared.WithClockAsync(() => shared.Probe.Completed.Count == 1);
        await storeless.StopAsync(Ct);

        var facts = Assert.Single(shared.Probe.Facts);
        Assert.False(facts.HasTransaction);
        Assert.Equal(SettlementKind.Complete, Assert.Single(shared.Broker.Settlements).Kind);
    }

    [Fact]
    public async Task A_storeless_subscription_never_writes_an_inbox_record()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, m => m.Subscribe("shipping", "shipping-consumer", o => o.UseMessageStore = false), subscribe: false);
        await app.StartAsync(Ct);
        var envelope = Incoming(app.Services.GetRequiredService<MessageSerializer>(), new ShipmentBooked(Guid.NewGuid(), "post"));

        await SendAsync(app, shared, envelope, envelope);
        await shared.WithClockAsync(() => shared.Probe.Completed.Count == 2);
        await app.StopAsync(Ct);

        // The handler is the only dedupe of a store-less consumer, so both copies ran it.
        Assert.Equal(2, shared.Probe.Completed.Count);
        Assert.Equal(0, shared.Measure.Sum("sinew.duplicates"));
        await using var probe = await shared.Store.BeginTransactionAsync(Ct);
        var inbox = await probe.RecordInboxAsync(new InboxEntry(null, "shipping-consumer", envelope.MessageId, [1]), Ct);
        Assert.Equal(InboxOutcome.Recorded, inbox);
    }

    [Fact]
    public async Task Publishing_from_a_storeless_handler_fails_with_a_clear_error_and_nothing_reaches_the_outbox()
    {
        await using var shared = new SharedInfrastructure();
        Exception? error = null;
        shared.Probe.Script = async (evt, facts, ct) =>
        {
            try
            {
                await facts.Dispatcher.PublishAsync(new CustomerNotified(evt.OrderId), ct);
            }
            catch (InvalidOperationException ex)
            {
                error = ex;
            }
        };
        await using var app = HostedApp.Create(shared, m => m.Subscribe("shipping", "shipping-consumer", o => o.UseMessageStore = false), subscribe: false);
        await app.StartAsync(Ct);

        await SendAsync(app, shared, Incoming(app.Services.GetRequiredService<MessageSerializer>(), new ShipmentBooked(Guid.NewGuid(), "post")));
        await shared.WithClockAsync(() => shared.Probe.Completed.Count == 1);
        await app.StopAsync(Ct);

        Assert.NotNull(error);
        Assert.Contains("store-less", error.Message, StringComparison.Ordinal);
        Assert.Contains("shipping-consumer", error.Message, StringComparison.Ordinal);
        var claimed = await shared.Store.ClaimOutboxAsync(new OutboxClaim(0, "probe", 99, 100, TimeSpan.FromMinutes(1)), Ct);
        Assert.Empty(claimed);
        Assert.Equal(0, shared.Measure.Sum("sinew.outbox.publish"));
    }

    [Fact]
    public async Task A_storeless_subscription_with_a_store_dedupe_strategy_fails_at_startup()
    {
        await using var shared = new SharedInfrastructure();

        var error = Assert.Throws<InvalidOperationException>(() => HostedApp.Create(
            shared,
            m => m.Subscribe("shipping", "shipping-consumer", o =>
            {
                o.UseMessageStore = false;
                o.Dedupe = DedupeStrategies.InboxAcceptingChangedPayload;
            }),
            subscribe: false));

        Assert.Contains("no message store", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_subscription_with_the_broker_managed_policy_abandons_without_a_delay_and_counts_no_attempts()
    {
        await using var shared = new SharedInfrastructure();
        var attempts = 0;
        shared.Probe.Script = (_, _, _) => Interlocked.Increment(ref attempts) <= 3 ? throw new InvalidOperationException("boom") : default;
        await using var app = HostedApp.Create(shared, m => m.Subscribe("shipping", "shipping-consumer", o => o.FailurePolicy = FailurePolicies.BrokerManaged), subscribe: false);
        await app.StartAsync(Ct);

        await SendAsync(app, shared, Incoming(app.Services.GetRequiredService<MessageSerializer>(), new ShipmentBooked(Guid.NewGuid(), "post")));
        await shared.WithClockAsync(() => shared.Probe.Completed.Count == 1);
        await app.StopAsync(Ct);

        var settlements = shared.Broker.Settlements;
        Assert.Equal([SettlementKind.RetryLater, SettlementKind.RetryLater, SettlementKind.RetryLater, SettlementKind.Complete], settlements.Select(s => s.Kind));
        Assert.All(settlements.Take(3), s => Assert.Null(s.Delay));
        Assert.Empty(shared.Broker.Rejected);
    }

    [Fact]
    public async Task A_subscription_runs_its_hooks_in_order_and_the_broker_records_the_failure_details()
    {
        await using var shared = new SharedInfrastructure();
        var steps = new ConcurrentQueue<string>();
        shared.Probe.Script = (_, _, _) =>
        {
            steps.Enqueue("handler");
            return default;
        };
        await using var app = HostedApp.Create(shared, m => m.Subscribe("shipping", "shipping-consumer", o =>
        {
            o.MaxDeliveryAttempts = 1;
            o.OnSucceeded = (_, _) =>
            {
                steps.Enqueue("onSucceeded");
                throw new InvalidOperationException("downstream down");
            };
            o.OnFailed = (context, _) =>
            {
                steps.Enqueue("onFailed:" + context.Decision.Kind);
                return default;
            };
        }), subscribe: false);
        await app.StartAsync(Ct);

        await SendAsync(app, shared, Incoming(app.Services.GetRequiredService<MessageSerializer>(), new ShipmentBooked(Guid.NewGuid(), "post")));
        await shared.WithClockAsync(() => shared.Broker.Rejected.Count == 1);
        await app.StopAsync(Ct);

        Assert.Equal(["handler", "onSucceeded", "onFailed:Reject"], steps);
        var rejected = Assert.Single(shared.Broker.Rejected);
        Assert.Equal(RejectReason.RetriesExhausted, rejected.Reason);
        Assert.Equal("The handler failed on 1 deliveries.", rejected.Description);
        Assert.Equal(typeof(InvalidOperationException).FullName, rejected.Properties?["exception.type"]);
    }
}
