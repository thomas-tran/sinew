using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Messaging.Tests.Publishing;

/// <summary>
/// The crash matrix of the outbox between the business commit and the consumer. The guarantee under test: a committed event is
/// never lost, and a duplicate the relay creates carries the same message ID, so the consumer's inbox removes it.
/// </summary>
public class OutboxCrashTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Wraps a sink and signals after each delivery was fully handled, so a test waits for the effect and not for a delay.</summary>
    private sealed class ObservedSink(IMessageSink inner) : IMessageSink
    {
        private readonly Channel<SettlementDecision> _settled = Channel.CreateUnbounded<SettlementDecision>();

        public async ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            var decision = await inner.OnMessageAsync(envelope, ct);
            _settled.Writer.TryWrite(decision);
            return decision;
        }

        public async Task WaitForDeliveriesAsync(int count)
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            for (var i = 0; i < count; i++)
            {
                await _settled.Reader.ReadAsync(guard.Token);
            }
        }
    }

    private static async Task<Guid> CommitOrderShippedAsync(OutboxApp app)
    {
        var evt = new OrderShipped(Guid.NewGuid(), "post");
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);
        using var _ = app.Transactions.Use(transaction);
        await app.Dispatcher.PublishAsync(evt, Ct);
        await transaction.CommitAsync(Ct);
        return evt.OrderId;
    }

    private static async Task<(ObservedSink Sink, List<OrderShipped> Handled)> ConsumerAsync(OutboxApp app)
    {
        var handled = new List<OrderShipped>();
        var consumer = new MessageConsumer(app.Store, app.Serializer, app.Stager, app.Time, new MessageConsumerOptions { Name = "shipping" }, app.Meters)
            .Handle<OrderShipped>((evt, _, _) =>
            {
                handled.Add(evt);
                return default;
            });
        var sink = new ObservedSink(consumer);
        var receiver = await app.Broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "shipping", Source = "shipping", MaxInFlight = 1 }, sink, Ct);
        await receiver.StartAsync(Ct);
        app.Track(receiver);
        return (sink, handled);
    }

    [Fact]
    public async Task Crash_after_commit_and_before_any_send_loses_nothing_a_new_relay_sends_the_event()
    {
        await using var app = OutboxApp.Create();
        var orderId = await CommitOrderShippedAsync(app);
        // The process dies here: no relay cycle ran. A restarted process builds a new relay over the same store.
        var restarted = app.CreateRelay("relay-after-restart");
        var sink = await app.ListenAsync("shipping");

        var result = await restarted.RunOnceAsync(Ct);

        var delivered = await sink.NextAsync();
        Assert.Equal(1, result.Sent);
        Assert.True(CloudEventsHeaders.TryRead(delivered.Headers, out var header, out _));
        Assert.Equal(orderId.ToString(), header.OrderingKey);
    }

    [Fact]
    public async Task Send_failure_after_commit_keeps_the_row_and_the_next_cycle_sends_it_once()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");
        await CommitOrderShippedAsync(app);
        app.Transport.BeforeSend = _ => new InvalidOperationException("broker down");

        var failed = await app.Relay.RunOnceAsync(Ct);
        app.Transport.BeforeSend = null;
        app.Time.Advance(TimeSpan.FromMinutes(1));
        var recovered = await app.Relay.RunOnceAsync(Ct);
        await sink.NextAsync();

        Assert.Equal(0, failed.Sent);
        Assert.Equal(1, failed.Released);
        Assert.Equal(1, recovered.Sent);
        Assert.Single(sink.Deliveries);
    }

    [Fact]
    public async Task Crash_after_send_and_before_mark_delivers_twice_with_one_message_id_and_the_consumer_handles_it_once()
    {
        await using var app = OutboxApp.Create();
        var (sink, handled) = await ConsumerAsync(app);
        await CommitOrderShippedAsync(app);
        app.Store.CrashOnNextMark = true;

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await app.Relay.RunOnceAsync(Ct));
        await sink.WaitForDeliveriesAsync(1);
        // The claim of the crashed cycle expires, then the relay resends the row it never marked as sent.
        app.Time.Advance(TimeSpan.FromSeconds(31));
        var resent = await app.Relay.RunOnceAsync(Ct);
        await sink.WaitForDeliveriesAsync(1);

        Assert.Equal(1, resent.Sent);
        Assert.Single(handled);
        Assert.Equal(1, app.Measure.Sum("sinew.duplicates"));
    }

    [Fact]
    public async Task Crash_after_send_does_not_lose_the_event_even_if_no_consumer_ever_saw_the_first_copy()
    {
        await using var app = OutboxApp.Create();
        await CommitOrderShippedAsync(app);
        app.Store.CrashOnNextMark = true;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await app.Relay.RunOnceAsync(Ct));
        app.Time.Advance(TimeSpan.FromSeconds(31));

        var resent = await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(1, resent.Sent);
    }

    [Fact]
    public async Task Rollback_of_the_business_transaction_stages_nothing_even_when_several_events_were_published()
    {
        await using var app = OutboxApp.Create();
        var sink = await app.ListenAsync("shipping");
        await using (var transaction = await app.Store.BeginTransactionAsync(Ct))
        {
            using var _ = app.Transactions.Use(transaction);
            await app.Dispatcher.PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), Ct);
            await app.Dispatcher.PublishAsync(new OrderShipped(Guid.NewGuid(), "post"), Ct);
        }

        var result = await app.Relay.RunOnceAsync(Ct);

        Assert.Equal(0, result.Sent);
        Assert.Empty(sink.Deliveries);
        Assert.Empty(await app.ClaimAllAsync());
    }
}
