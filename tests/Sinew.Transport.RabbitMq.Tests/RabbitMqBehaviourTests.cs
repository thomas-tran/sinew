using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;
using Sinew.Messaging;
using static Sinew.Transport.RabbitMq.Tests.RabbitMqHarness;

namespace Sinew.Transport.RabbitMq.Tests;

/// <summary>Behaviour the conformance kit does not cover, against a real broker.</summary>
[Trait("Category", "Integration")]
public sealed class RabbitMqBehaviourTests(RabbitMqFixture broker)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_rejected_message_is_kept_in_the_dead_letter_queue_with_its_reason_and_properties()
    {
        await using var harness = new RabbitMqHarness(broker);
        var queue = RabbitMqFixture.NewQueueName();
        var id = NewId();
        var props = new Dictionary<string, string> { ["case"] = "42" };
        var listener = await harness.ListenAsync(queue, (_, _) => new ValueTask<SettlementDecision>(SettlementDecision.Reject("UnknownContract", "no handler", props)));

        await harness.SendAsync(queue, Envelope(id, [9, 9]));
        await listener.NextAsync();
        var (connection, channel) = await broker.OpenRawAsync();
        await using var _ = connection;
        var dead = await WaitForGetAsync(channel, queue + ".dead");

        Assert.Equal([9, 9], dead.Body.ToArray());
        Assert.Equal("UnknownContract", Text(dead.BasicProperties.Headers!["sinew.reject-reason"]));
        Assert.Equal("no handler", Text(dead.BasicProperties.Headers["sinew.reject-description"]));
        Assert.Equal("42", Text(dead.BasicProperties.Headers["sinew.reject.case"]));
        Assert.Equal(id, dead.BasicProperties.MessageId);
        Assert.Equal(0u, (await channel.QueueDeclarePassiveAsync(queue, Ct)).MessageCount);
    }

    [Fact]
    public async Task With_the_dead_letter_queue_off_a_rejected_message_is_dropped_and_no_dead_queue_exists()
    {
        await using var harness = new RabbitMqHarness(broker, o => o.DeadLetterQueue = false);
        var queue = RabbitMqFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue, (_, _) => new ValueTask<SettlementDecision>(SettlementDecision.Reject("Bad")));

        await harness.SendAsync(queue, Envelope(NewId()));
        await listener.NextAsync();
        await Task.Delay(500, Ct);
        var (connection, channel) = await broker.OpenRawAsync();
        await using var _ = connection;

        Assert.Equal(0u, (await channel.QueueDeclarePassiveAsync(queue, Ct)).MessageCount);
        await Assert.ThrowsAnyAsync<Exception>(async () => await channel.QueueDeclarePassiveAsync(queue + ".dead", Ct));
    }

    [Fact]
    public async Task A_fan_out_exchange_gives_every_consumer_its_own_copy()
    {
        await using var harness = new RabbitMqHarness(broker);
        var exchange = RabbitMqFixture.NewQueueName();
        harness.Transport.Options.Exchange(exchange);
        var billing = await harness.ListenAsync(exchange, subscription: "billing");
        var shipping = await harness.ListenAsync(exchange, subscription: "shipping");
        var id = NewId();

        await harness.SendAsync(exchange, Envelope(id));

        Assert.Equal(id, IdOf(await billing.NextAsync()));
        Assert.Equal(id, IdOf(await shipping.NextAsync()));
    }

    [Fact]
    public async Task A_send_to_an_exchange_with_no_bound_queue_succeeds_and_the_message_is_gone()
    {
        var exchange = RabbitMqFixture.NewQueueName();
        await using var harness = new RabbitMqHarness(broker, o => o.Exchange(exchange));
        await harness.SendAsync(exchange, Envelope(NewId()));
        var billing = await harness.ListenAsync(exchange, subscription: "billing");
        var later = NewId();

        await harness.SendAsync(exchange, Envelope(later));

        Assert.Equal(later, IdOf(await billing.NextAsync()));
    }

    [Fact]
    public async Task A_send_to_an_exchange_that_requires_a_bound_queue_fails_until_one_is_bound()
    {
        var exchange = RabbitMqFixture.NewQueueName();
        await using var harness = new RabbitMqHarness(broker, o => o.Exchange(exchange).RequireBoundQueue(exchange));
        var sender = await harness.SenderAsync(exchange);
        var batch = new[] { Envelope(NewId()), Envelope(NewId()) };

        var error = await Assert.ThrowsAsync<SendBatchException>(async () => await sender.SendBatchAsync(batch, Ct));
        var billing = await harness.ListenAsync(exchange, subscription: "billing");
        await sender.SendBatchAsync(batch, Ct);

        Assert.Equal([0, 1], error.FailedIndexes);
        Assert.Contains(exchange, error.InnerException!.Message, StringComparison.Ordinal);
        Assert.Equal(batch[0].MessageId, IdOf(await billing.NextAsync()));
        Assert.Equal(batch[1].MessageId, IdOf(await billing.NextAsync()));
    }

    [Fact]
    public async Task Requiring_a_bound_queue_on_one_exchange_leaves_the_others_as_they_were()
    {
        var required = RabbitMqFixture.NewQueueName();
        var optional = RabbitMqFixture.NewQueueName();
        await using var harness = new RabbitMqHarness(broker, o => o.Exchange(required).Exchange(optional).RequireBoundQueue(required));

        await harness.SendAsync(optional, Envelope(NewId()));

        await Assert.ThrowsAsync<SendBatchException>(async () => await harness.SendAsync(required, Envelope(NewId())));
    }

    [Fact]
    public async Task Consumers_of_one_queue_compete_and_each_message_is_handled_once()
    {
        await using var harness = new RabbitMqHarness(broker);
        var queue = RabbitMqFixture.NewQueueName();
        var first = await harness.ListenAsync(queue, maxInFlight: 4);
        var second = await harness.ListenAsync(queue, maxInFlight: 4, subscription: "other");
        var ids = Enumerable.Range(0, 40).Select(_ => NewId()).ToArray();

        await (await harness.SenderAsync(queue)).SendBatchAsync(ids.Select(id => Envelope(id)).ToArray(), Ct);
        for (var i = 0; i < 300 && first.Deliveries.Length + second.Deliveries.Length < ids.Length; i++)
        {
            await Task.Delay(100, Ct);
        }

        await Task.Delay(500, Ct);
        var seen = first.Deliveries.Concat(second.Deliveries).Select(IdOf).ToArray();

        Assert.Equal(ids.Order(StringComparer.Ordinal), seen.Order(StringComparer.Ordinal));
        Assert.NotEmpty(first.Deliveries);
        Assert.NotEmpty(second.Deliveries);
    }

    [Fact]
    public async Task Existing_topology_mode_refuses_a_queue_that_is_missing_and_names_it()
    {
        await using var harness = new RabbitMqHarness(broker, o => o.Topology = RabbitMqTopologyMode.Existing);
        var queue = RabbitMqFixture.NewQueueName();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.SenderAsync(queue));

        Assert.Contains(queue, error.Message, StringComparison.Ordinal);
        Assert.Contains("does not exist", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Existing_topology_mode_declares_nothing_and_works_on_queues_made_beforehand()
    {
        var queue = RabbitMqFixture.NewQueueName();
        await using (var maker = new RabbitMqHarness(broker))
        {
            await maker.SenderAsync(queue);
            await using var receiver = await maker.Transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s", Source = queue }, new RabbitMqHarness.Listener(null), Ct);
        }

        await using var harness = new RabbitMqHarness(broker, o => o.Topology = RabbitMqTopologyMode.Existing);
        var listener = await harness.ListenAsync(queue);
        var id = NewId();

        await harness.SendAsync(queue, Envelope(id));

        Assert.Equal(id, IdOf(await listener.NextAsync()));
    }

    [Fact]
    public async Task A_send_to_a_queue_that_is_not_there_fails_instead_of_losing_the_message()
    {
        await using var harness = new RabbitMqHarness(broker, o => o.Topology = RabbitMqTopologyMode.ExistingUnchecked);
        var sender = await harness.SenderAsync(RabbitMqFixture.NewQueueName());

        var error = await Assert.ThrowsAsync<SendBatchException>(async () =>
            await sender.SendBatchAsync(new[] { Envelope(NewId()), Envelope(NewId()) }, Ct));

        Assert.Equal([0, 1], error.FailedIndexes);
    }

    [Fact]
    public async Task A_message_above_the_size_limit_is_refused_by_name_and_the_batch_prefix_before_it_is_sent()
    {
        await using var harness = new RabbitMqHarness(broker, o => o.MaxMessageBytes = 4096);
        var queue = RabbitMqFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue);
        var small = NewId();
        var big = NewId();
        var sender = await harness.SenderAsync(queue);

        var error = await Assert.ThrowsAsync<SendBatchException>(async () =>
            await sender.SendBatchAsync(new[] { Envelope(small), Envelope(big, new byte[8192]), Envelope(NewId()) }, Ct));

        Assert.Equal([1, 2], error.FailedIndexes);
        Assert.Contains(big, error.InnerException!.Message, StringComparison.Ordinal);
        Assert.Equal(small, IdOf(await listener.NextAsync()));
    }

    [Fact]
    public async Task A_retry_waits_in_a_retry_queue_and_the_delivery_count_keeps_growing_across_copies()
    {
        await using var harness = new RabbitMqHarness(broker);
        var queue = RabbitMqFixture.NewQueueName();
        var id = NewId();
        var listener = await harness.ListenAsync(queue, (env, _) => new ValueTask<SettlementDecision>(
            env.DeliveryCount < 3 ? SettlementDecision.RetryLater(TimeSpan.FromMilliseconds(500)) : SettlementDecision.Complete));

        await harness.SendAsync(queue, Envelope(id));
        var counts = new List<int>();
        for (var i = 0; i < 3; i++)
        {
            var delivery = await listener.NextAsync();
            Assert.Equal(id, IdOf(delivery));
            counts.Add(delivery.DeliveryCount);
        }

        Assert.Equal([1, 2, 3], counts);
        Assert.Equal(id, listener.Deliveries[^1].NativeMessageId);
    }

    [Fact]
    public async Task A_retry_longer_than_the_last_step_waits_the_last_step()
    {
        await using var harness = new RabbitMqHarness(broker, o =>
        {
            o.RetryDelays.Clear();
            o.RetryDelays.Add(TimeSpan.FromMilliseconds(500));
        });
        var queue = RabbitMqFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue, (env, _) => new ValueTask<SettlementDecision>(
            env.DeliveryCount == 1 ? SettlementDecision.RetryLater(TimeSpan.FromHours(1)) : SettlementDecision.Complete));

        await harness.SendAsync(queue, Envelope(NewId()));
        await listener.NextAsync();
        var second = await listener.NextAsync();

        Assert.Equal(2, second.DeliveryCount);
    }

    [Fact]
    public async Task An_ordered_queue_delivers_in_send_order_even_when_a_message_is_retried()
    {
        await using var harness = new RabbitMqHarness(broker);
        var queue = RabbitMqFixture.NewQueueName();
        var ids = Enumerable.Range(0, 6).Select(_ => NewId()).ToArray();
        var listener = await harness.ListenAsync(queue, (env, _) => new ValueTask<SettlementDecision>(
            IdOf(env) == ids[2] && env.DeliveryCount == 1 ? SettlementDecision.RetryLater(TimeSpan.FromMilliseconds(300)) : SettlementDecision.Complete),
            maxInFlight: 4, ordered: true);

        await (await harness.SenderAsync(queue, ordered: true)).SendBatchAsync(ids.Select(id => Envelope(id)).ToArray(), Ct);
        var order = new List<string>();
        for (var i = 0; i < ids.Length + 1; i++)
        {
            order.Add(IdOf(await listener.NextAsync()));
        }

        Assert.Equal([ids[0], ids[1], ids[2], ids[2], ids[3], ids[4], ids[5]], order);
    }

    [Fact]
    public async Task A_route_and_a_subscription_that_disagree_on_ordering_fail_with_an_explanation()
    {
        await using var harness = new RabbitMqHarness(broker);
        var queue = RabbitMqFixture.NewQueueName();
        await harness.SenderAsync(queue, ordered: true);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.ListenAsync(queue, ordered: false));

        Assert.Contains("agree on ordering", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sender_that_declares_without_ordering_accepts_a_queue_an_ordered_subscription_created()
    {
        await using var harness = new RabbitMqHarness(broker);
        var queue = RabbitMqFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue, ordered: true);
        var id = NewId();

        await harness.SendAsync(queue, Envelope(id));

        Assert.Equal(id, IdOf(await listener.NextAsync()));
    }

    [Fact]
    public async Task A_message_with_a_timestamp_outside_the_date_range_is_delivered_and_does_not_hold_its_place()
    {
        await using var harness = new RabbitMqHarness(broker);
        var queue = RabbitMqFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue);
        var (connection, channel) = await broker.OpenRawAsync();
        await using var _ = connection;
        var odd = new BasicProperties
        {
            MessageId = "odd",
            Timestamp = new AmqpTimestamp(long.MaxValue),
            Headers = new Dictionary<string, object?> { ["stamp"] = new AmqpTimestamp(long.MaxValue) },
        };
        await channel.BasicPublishAsync(string.Empty, queue, mandatory: false, odd, new byte[] { 1 }, Ct);
        var first = await listener.NextAsync();
        var next = NewId();
        await harness.SendAsync(queue, Envelope(next));
        var second = await listener.NextAsync();

        Assert.Equal("odd", first.NativeMessageId);
        Assert.Null(first.EnqueuedAt);
        Assert.True(first.Headers.ContainsKey("stamp"));
        Assert.Equal(next, IdOf(second));
    }

    [Fact]
    public async Task A_deferred_message_stays_unsettled_until_the_host_completes_it()
    {
        await using var harness = new RabbitMqHarness(broker);
        var queue = RabbitMqFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue, (_, _) => new ValueTask<SettlementDecision>(SettlementDecision.Deferred));
        await harness.SendAsync(queue, Envelope(NewId()));
        var delivery = await listener.NextAsync();
        var (connection, channel) = await broker.OpenRawAsync();
        await using var _ = connection;

        Assert.True(await listener.NothingWithinAsync(TimeSpan.FromSeconds(1)));
        await delivery.Received.CompleteAsync(Ct);
        await Task.Delay(300, Ct);

        Assert.Equal(0u, (await channel.QueueDeclarePassiveAsync(queue, Ct)).MessageCount);
        Assert.True(await listener.NothingWithinAsync(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task Stopping_with_a_message_in_flight_returns_it_to_the_queue()
    {
        await using var harness = new RabbitMqHarness(broker);
        var queue = RabbitMqFixture.NewQueueName();
        var gate = new TaskCompletionSource();
        var listener = await harness.ListenAsync(queue, async (_, ct) =>
        {
            await gate.Task.WaitAsync(ct);
            return SettlementDecision.Complete;
        });
        await harness.SendAsync(queue, Envelope(NewId()));
        await listener.NextAsync();

        await listener.Receiver.StopAsync(new DrainOptions(TimeSpan.FromMilliseconds(200)), Ct);
        var (connection, channel) = await broker.OpenRawAsync();
        await using var _ = connection;

        var count = 0u;
        for (var i = 0; i < 50 && count == 0; i++)
        {
            count = (await channel.QueueDeclarePassiveAsync(queue, Ct)).MessageCount;
            await Task.Delay(100, Ct);
        }

        Assert.Equal(1u, count);
    }

    [Fact]
    public async Task The_receiver_reports_the_backlog()
    {
        await using var harness = new RabbitMqHarness(broker);
        var queue = RabbitMqFixture.NewQueueName();
        var gate = new TaskCompletionSource();
        var listener = await harness.ListenAsync(queue, async (_, ct) =>
        {
            await gate.Task.WaitAsync(ct);
            return SettlementDecision.Complete;
        });
        await (await harness.SenderAsync(queue)).SendBatchAsync(Enumerable.Range(0, 5).Select(_ => Envelope(NewId())).ToArray(), Ct);
        await listener.NextAsync();
        await Task.Delay(500, Ct);

        var backlog = await ((IBacklogReportingReceiver)listener.Receiver).GetBacklogAsync(Ct);

        Assert.Equal(4, backlog);
        gate.SetResult();
    }

    [Fact]
    public async Task A_queue_deleted_under_a_consumer_is_reported_as_a_fault()
    {
        await using var harness = new RabbitMqHarness(broker);
        var queue = RabbitMqFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue);
        var (connection, channel) = await broker.OpenRawAsync();
        await using var _ = connection;

        await channel.QueueDeleteAsync(queue, cancellationToken: Ct);
        var faulted = ((IFaultReportingReceiver)listener.Receiver).Faulted;

        Assert.Same(faulted, await Task.WhenAny(faulted, Task.Delay(TimeSpan.FromSeconds(30), Ct)));
        Assert.Contains(queue, (await faulted).Message, StringComparison.Ordinal);
    }

    private static async Task<BasicGetResult> WaitForGetAsync(IChannel channel, string queue)
    {
        for (var i = 0; i < 100; i++)
        {
            var result = await channel.BasicGetAsync(queue, autoAck: true, Ct);
            if (result is not null)
            {
                return result;
            }

            await Task.Delay(100, Ct);
        }

        throw new TimeoutException($"Nothing arrived in {queue}.");
    }

    private static string Text(object? value) => value is byte[] bytes ? Encoding.UTF8.GetString(bytes) : (string)value!;

    [Fact]
    public async Task A_message_returned_to_the_queue_many_times_is_not_dropped_by_the_brokers_delivery_limit()
    {
        await using var harness = new RabbitMqHarness(broker);
        var queue = RabbitMqFixture.NewQueueName();
        await harness.SendAsync(queue, Envelope(NewId()));
        var (connection, channel) = await broker.OpenRawAsync();
        await using var _ = connection;

        for (var i = 0; i < 30; i++)
        {
            var result = await channel.BasicGetAsync(queue, autoAck: false, Ct);
            Assert.NotNull(result);
            await channel.BasicNackAsync(result.DeliveryTag, multiple: false, requeue: true, Ct);
        }

        Assert.NotNull(await channel.BasicGetAsync(queue, autoAck: true, Ct));
    }
}
