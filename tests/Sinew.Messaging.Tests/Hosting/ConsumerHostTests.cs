using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>The hosted relay and receivers deliver a published integration event to its <c>IEventHandler</c> (the gap ADR M1 left open).</summary>
public class ConsumerHostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Published_integration_event_reaches_its_IEventHandler_through_the_hosted_relay_and_receiver()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared);
        await app.StartAsync(Ct);
        var orderId = Guid.NewGuid();

        await app.PublishAsync(new ShipmentBooked(orderId, "post"), Ct);
        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        await app.StopAsync(Ct);

        Assert.Equal([orderId], shared.Probe.Completed);
    }

    [Fact]
    public async Task Event_handler_runs_as_a_workload_caller_inside_the_consumer_transaction()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared);
        await app.StartAsync(Ct);

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        await app.StopAsync(Ct);

        var facts = Assert.Single(shared.Probe.Facts);
        Assert.Equal(CallerKind.Workload, facts.CallerKind);
        Assert.True(facts.HasTransaction);
    }

    [Fact]
    public async Task Event_handler_sees_the_tenant_of_the_message()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared);
        await app.StartAsync(Ct);
        var stager = app.Services.GetRequiredService<MessageStager>();
        await using (var transaction = await app.Store.BeginTransactionAsync(Ct))
        {
            await stager.StageAsync(transaction, new ShipmentBooked(Guid.NewGuid(), "post"), new StageOptions { Tenant = "acme" }, Ct);
            await transaction.CommitAsync(Ct);
        }

        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        await app.StopAsync(Ct);

        Assert.Equal("acme", Assert.Single(shared.Probe.Facts).Tenant);
    }

    [Fact]
    public async Task Redelivered_event_runs_the_handler_once()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared);
        await app.StartAsync(Ct);
        var orderId = Guid.NewGuid();
        // The broker delivers one message twice. The outbox no longer allows two rows with one ID, so the copy is sent below the outbox.
        var message = app.Services.GetRequiredService<MessageSerializer>().Serialize(new ShipmentBooked(orderId, "post"));
        var sender = await shared.Broker.CreateSenderAsync(new SenderDescriptor { Route = message.Destination, Destination = message.Destination }, Ct);
        var envelope = new OutgoingEnvelope(
            message.Header.Id, message.Header.Contract.Name, message.Header.Source, null, null, null, null, null,
            message.Header.ContentType, CloudEventsHeaders.Write(message.Header), message.Payload);
        await sender.SendBatchAsync(new[] { envelope, envelope }, Ct);

        await shared.WithClockAsync(() => shared.Measure.Sum("sinew.consumer.handled", "sinew.outcome", "duplicate") == 1);
        await app.StopAsync(Ct);

        Assert.Single(shared.Probe.Completed);
    }

    [Fact]
    public async Task Handler_that_publishes_stages_the_follow_up_in_the_consumer_transaction_so_a_failed_attempt_stages_nothing()
    {
        await using var shared = new SharedInfrastructure();
        var attempts = 0;
        shared.Probe.Script = async (evt, facts, ct) =>
        {
            await facts.Dispatcher.PublishAsync(new CustomerNotified(evt.OrderId), ct);
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("first attempt fails after publishing");
            }
        };
        await using var app = HostedApp.Create(shared);
        var follow = new CollectingSink();
        await using var listener = await shared.Broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "probe", Source = "notifications", MaxInFlight = 1 }, follow, Ct);
        await listener.StartAsync(Ct);
        await app.StartAsync(Ct);

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(follow.NextAsync());
        await shared.WithClockAsync(() => shared.Probe.Completed.Count == 1);
        await app.StopAsync(Ct);

        Assert.Equal(2, shared.Probe.Entered.Count);
        Assert.Single(follow.Deliveries);
    }

    [Fact]
    public async Task Message_without_a_handler_is_refused_with_a_reason_and_never_retried()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared);
        await app.StartAsync(Ct);

        await app.PublishAsync(new ShipmentLost(Guid.NewGuid()), Ct);
        await shared.WithClockAsync(() => shared.Broker.Rejected.Count == 1);
        await app.StopAsync(Ct);

        Assert.Equal(RejectReason.NoHandler, Assert.Single(shared.Broker.Rejected).Reason);
    }

    [Fact]
    public async Task Failing_handler_is_retried_with_backoff_until_it_succeeds()
    {
        await using var shared = new SharedInfrastructure();
        var attempts = 0;
        shared.Probe.Script = (_, _, _) => Interlocked.Increment(ref attempts) < 3 ? throw new InvalidOperationException("transient") : default;
        await using var app = HostedApp.Create(shared);
        await app.StartAsync(Ct);

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(() => shared.Probe.Completed.Count == 1);
        await app.StopAsync(Ct);

        Assert.Equal(3, shared.Probe.Entered.Count);
        Assert.Empty(shared.Broker.Rejected);
    }

    [Fact]
    public void Subscribe_without_UseHost_fails_at_registration_because_nothing_would_receive()
    {
        var services = new ServiceCollection();
        services.AddSinew();

        var failure = Assert.Throws<InvalidOperationException>(() => services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.Subscribe("shipping", "shipping-consumer");
        }));

        Assert.Contains("UseHost", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Subscribing_twice_with_one_consumer_name_fails_because_the_inbox_is_per_consumer_name()
    {
        var services = new ServiceCollection();
        services.AddSinew();

        var failure = Assert.Throws<InvalidOperationException>(() => services.AddSinewMessaging(messaging =>
        {
            messaging.UseInMemoryStore();
            messaging.UseInMemoryTransport();
            messaging.Subscribe("shipping", "shared-name");
            messaging.Subscribe("notifications", "shared-name");
            messaging.UseHost();
        }));

        Assert.Contains("shared-name", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Receiver_only_host_does_not_run_the_relay()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.RunRelay = false));
        await app.StartAsync(Ct);
        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);

        // Time passes: a running relay would have sent the row during these cycles.
        await shared.WithClockAsync(() => shared.Time.GetUtcNow() > new DateTimeOffset(2026, 12, 6, 9, 1, 0, TimeSpan.Zero));
        await app.StopAsync(Ct);

        Assert.Empty(shared.Probe.Entered);
        Assert.Single(await ClaimAllAsync(shared.Store));
    }

    [Fact]
    public async Task Relay_only_host_sends_but_does_not_receive()
    {
        await using var shared = new SharedInfrastructure();
        var collected = new CollectingSink();
        await using var listener = await shared.Broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "probe", Source = "shipping", MaxInFlight = 1 }, collected, Ct);
        await listener.StartAsync(Ct);
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.RunReceivers = false), subscribe: false);
        await app.StartAsync(Ct);

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(collected.NextAsync());
        await app.StopAsync(Ct);

        Assert.Empty(shared.Probe.Entered);
        Assert.Single(collected.Deliveries);
    }

    /// <summary>Reads what is still unsent without disturbing a relay: claims under a fence no relay has.</summary>
    internal static async Task<IReadOnlyList<ClaimedOutboxMessage>> ClaimAllAsync(IMessageStore store) =>
        await store.ClaimOutboxAsync(new OutboxClaim(0, "probe", 999, 100, TimeSpan.FromMinutes(1)), CancellationToken.None);
}
