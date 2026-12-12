using System;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging;
using static Sinew.Transport.RabbitMq.Tests.RabbitMqHarness;

namespace Sinew.Transport.RabbitMq.Tests;

/// <summary>Failure matrix, broker outage: the connection is cut while a consumer is attached and a message is in flight, then the network comes back.</summary>
[Trait("Category", "Integration")]
public sealed class RabbitMqRecoveryTests(RabbitMqFixture broker)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_consumer_keeps_receiving_after_the_connection_is_cut_and_comes_back()
    {
        await using var proxy = new TcpProxy(broker.Uri);
        await using var harness = new RabbitMqHarness(broker, uri: proxy.Uri, fastRecovery: true);
        var queue = RabbitMqFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue);
        var before = NewId();
        await harness.SendAsync(queue, Envelope(before));
        Assert.Equal(before, IdOf(await listener.NextAsync()));

        proxy.Down();
        await Task.Delay(500, Ct);
        proxy.Up();
        var after = NewId();
        var (connection, channel) = await broker.OpenRawAsync();
        await using var _ = connection;
        await channel.BasicPublishAsync(string.Empty, queue, mandatory: false, new RabbitMQ.Client.BasicProperties { MessageId = after, Headers = new System.Collections.Generic.Dictionary<string, object?>() }, new byte[] { 1 }, Ct);

        var delivery = await listener.NextAsync();
        while (delivery.NativeMessageId == before)
        {
            delivery = await listener.NextAsync();
        }

        Assert.Equal(after, delivery.NativeMessageId);
        var faulted = ((IFaultReportingReceiver)listener.Receiver).Faulted;
        Assert.False(faulted.IsCompleted, faulted.IsCompleted ? (await faulted).Message : null);
    }

    [Fact]
    public async Task A_send_attempted_while_the_connection_recovers_does_not_end_the_consumers_of_the_transport()
    {
        await using var proxy = new TcpProxy(broker.Uri);
        await using var harness = new RabbitMqHarness(broker, uri: proxy.Uri, fastRecovery: true);
        var queue = RabbitMqFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue);
        var sender = await harness.SenderAsync(queue);
        var before = NewId();
        await sender.SendBatchAsync(new[] { Envelope(before) }, Ct);
        Assert.Equal(before, IdOf(await listener.NextAsync()));

        proxy.Down();
        await Task.Delay(500, Ct);
        await Assert.ThrowsAsync<SendBatchException>(async () => await sender.SendBatchAsync(new[] { Envelope(NewId()) }, Ct));
        proxy.Up();
        var after = NewId();
        var (connection, channel) = await broker.OpenRawAsync();
        await using var _ = connection;
        await channel.BasicPublishAsync(string.Empty, queue, mandatory: false, new RabbitMQ.Client.BasicProperties { MessageId = after, Headers = new System.Collections.Generic.Dictionary<string, object?>() }, new byte[] { 1 }, Ct);

        var delivery = await listener.NextAsync();
        while (delivery.NativeMessageId != after)
        {
            delivery = await listener.NextAsync();
        }

        Assert.Equal(after, delivery.NativeMessageId);
    }

    [Fact]
    public async Task A_consumer_whose_connection_the_application_closed_reports_a_fault()
    {
        await using var harness = new RabbitMqHarness(broker);
        var queue = RabbitMqFixture.NewQueueName();
        var listener = await harness.ListenAsync(queue);

        await harness.Transport.DisposeAsync();

        var faulted = ((IFaultReportingReceiver)listener.Receiver).Faulted;
        var finished = await Task.WhenAny(faulted, Task.Delay(TimeSpan.FromSeconds(10), Ct));
        Assert.Same(faulted, finished);
    }

    [Fact]
    public async Task A_message_in_flight_when_the_connection_drops_is_redelivered_and_the_late_settlement_is_not_an_error()
    {
        await using var proxy = new TcpProxy(broker.Uri);
        await using var harness = new RabbitMqHarness(broker, uri: proxy.Uri, fastRecovery: true);
        var queue = RabbitMqFixture.NewQueueName();
        var release = new TaskCompletionSource();
        var listener = await harness.ListenAsync(queue, async (env, ct) =>
        {
            if (env.DeliveryCount == 1)
            {
                await release.Task.WaitAsync(ct);
            }

            return SettlementDecision.Complete;
        });
        var id = NewId();
        await harness.SendAsync(queue, Envelope(id));
        var first = await listener.NextAsync();

        proxy.Down();
        await Task.Delay(500, Ct);
        proxy.Up();
        var second = await listener.NextAsync();
        release.SetResult();
        await Task.Delay(500, Ct);

        Assert.Equal(1, first.DeliveryCount);
        Assert.Equal(id, IdOf(second));
        Assert.True(second.DeliveryCount >= 2);
        var faulted = ((IFaultReportingReceiver)listener.Receiver).Faulted;
        Assert.False(faulted.IsCompleted, faulted.IsCompleted ? (await faulted).Message : null);
    }

    [Fact]
    public async Task A_send_while_the_broker_is_unreachable_fails_with_the_whole_batch_named_and_works_when_it_is_back()
    {
        await using var proxy = new TcpProxy(broker.Uri);
        await using var harness = new RabbitMqHarness(broker, uri: proxy.Uri, fastRecovery: true);
        var queue = RabbitMqFixture.NewQueueName();
        var sender = await harness.SenderAsync(queue);
        await sender.SendBatchAsync(new[] { Envelope(NewId()) }, Ct);

        proxy.Down();
        var error = await Assert.ThrowsAsync<SendBatchException>(async () =>
            await sender.SendBatchAsync(new[] { Envelope(NewId()), Envelope(NewId()) }, Ct));
        proxy.Up();
        await Task.Delay(1500, Ct);
        await sender.SendBatchAsync(new[] { Envelope(NewId()) }, Ct);

        Assert.Equal([0, 1], error.FailedIndexes);
        var (connection, channel) = await broker.OpenRawAsync();
        await using var _ = connection;
        Assert.Equal(2u, (await channel.QueueDeclarePassiveAsync(queue, Ct)).MessageCount);
    }
}
