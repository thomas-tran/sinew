using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew.Messaging;

namespace Sinew.Transport.InMemory.Tests;

public class SettlementWaitTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_wait_that_began_first_ends_when_the_message_is_settled()
    {
        await using var transport = new InMemoryTransport("memory", _time);
        await using var receiver = await ReceiveAsync(transport, "q", SettlementDecision.Complete);

        var wait = transport.WaitForSettlementAsync(m => m.Headers["ce_id"] == "b", Guard, Ct);
        await SendAsync(transport, "q", "a");
        await SendAsync(transport, "q", "b");
        var settled = await wait;

        Assert.Equal("b", settled.Headers["ce_id"]);
        Assert.Equal("q", settled.Source);
        Assert.Equal(SettlementKind.Complete, settled.Kind);
    }

    [Fact]
    public async Task A_settlement_recorded_before_the_wait_counts()
    {
        await using var transport = new InMemoryTransport("memory", _time);
        await using var receiver = await ReceiveAsync(transport, "q", SettlementDecision.Complete);
        await SendAsync(transport, "q", "a");
        await transport.WaitForSettlementAsync(_ => true, Guard, Ct);

        var again = await transport.WaitForSettlementAsync(m => m.Headers["ce_id"] == "a", Guard, Ct);

        Assert.Same(transport.Settlements[0], again);
    }

    [Fact]
    public async Task Two_queues_that_carry_the_same_message_are_told_apart_by_source()
    {
        await using var transport = new InMemoryTransport("memory", _time);
        await using var first = await ReceiveAsync(transport, "first", SettlementDecision.Complete);
        await using var second = await ReceiveAsync(transport, "second", SettlementDecision.Reject("Unwanted"));
        await SendAsync(transport, "first", "a");
        await SendAsync(transport, "second", "a");

        var settled = await transport.WaitForSettlementAsync(m => m.Source == "second", Guard, Ct);

        Assert.Equal("Unwanted", settled.Reason);
    }

    [Fact]
    public async Task A_wait_that_times_out_says_what_was_settled_and_leaks_no_payload()
    {
        await using var transport = new InMemoryTransport("memory", _time);
        await using var receiver = await ReceiveAsync(transport, "q", SettlementDecision.Reject("UnknownContract"));
        await SendAsync(transport, "q", "a");
        await transport.WaitForSettlementAsync(_ => true, Guard, Ct);

        var failure = await Assert.ThrowsAsync<TimeoutException>(
            () => transport.WaitForSettlementAsync(m => m.Kind == SettlementKind.Complete, TimeSpan.FromMilliseconds(50), Ct));

        Assert.Contains("orders.order-placed", failure.Message, StringComparison.Ordinal);
        Assert.Contains("from 'q': Reject (UnknownContract)", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wait_that_times_out_with_nothing_settled_says_so()
    {
        await using var transport = new InMemoryTransport("memory", _time);

        var failure = await Assert.ThrowsAsync<TimeoutException>(
            () => transport.WaitForSettlementAsync(_ => true, TimeSpan.FromMilliseconds(20), Ct));

        Assert.Contains("No message was settled", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cancelled_wait_is_cancelled_not_timed_out()
    {
        await using var transport = new InMemoryTransport("memory", _time);
        using var stop = new CancellationTokenSource();
        var wait = transport.WaitForSettlementAsync(_ => true, Guard, stop.Token);

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

    [Fact]
    public async Task Many_waits_and_settlements_at_once_lose_no_wake_up()
    {
        await using var transport = new InMemoryTransport("memory", _time);
        await using var receiver = await ReceiveAsync(transport, "q", SettlementDecision.Complete);
        var waits = new List<Task<SettledMessage>>();
        for (var i = 0; i < 200; i++)
        {
            var id = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            waits.Add(Task.Run(() => transport.WaitForSettlementAsync(m => m.Headers["ce_id"] == id, Guard, Ct), Ct));
            await SendAsync(transport, "q", id);
        }

        var settled = await Task.WhenAll(waits);

        Assert.Equal(200, settled.Length);
    }

    [Fact]
    public void One_transport_registered_with_two_providers_is_the_same_broker_and_outlives_them()
    {
        var broker = new InMemoryTransport("shared", _time);
        using var first = Provider(broker);
        using var second = Provider(broker);

        Assert.Same(broker, first.GetRequiredService<ITransport>());
        Assert.Same(broker, second.GetRequiredService<ITransport>());
        Assert.Same(broker, second.GetRequiredService<InMemoryTransport>());
    }

    [Fact]
    public void Registering_no_transport_is_refused() =>
        Assert.Throws<ArgumentNullException>(() => Provider(null!));

    private static ServiceProvider Provider(InMemoryTransport broker) =>
        new ServiceCollection().AddSinew().AddSinewMessaging(messaging =>
        {
            messaging.ServiceName = "tests";
            messaging.UseInMemoryStore();
            messaging.UseSharedInMemoryTransport(broker);
        }).BuildServiceProvider();

    private static async Task SendAsync(InMemoryTransport transport, string queue, string id)
    {
        var sender = await transport.CreateSenderAsync(new SenderDescriptor { Route = "r", Destination = queue }, Ct);
        await sender.SendBatchAsync(
            new[]
            {
                new OutgoingEnvelope(
                    Guid.NewGuid().ToString("D"), "orders.order-placed", "/services/orders", null, null, null, null, null, "application/json",
                    new Dictionary<string, string> { ["ce_id"] = id, ["ce_type"] = "orders.order-placed" }, "secret"u8.ToArray()),
            },
            Ct);
    }

    private static async Task<IReceiver> ReceiveAsync(InMemoryTransport transport, string queue, SettlementDecision decision)
    {
        var receiver = await transport.CreateReceiverAsync(new SubscriptionDescriptor { Subscription = "s-" + queue, Source = queue }, new FixedSink(decision), Ct);
        await receiver.StartAsync(Ct);
        return receiver;
    }

    private sealed class FixedSink(SettlementDecision decision) : IMessageSink
    {
        public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct) => new(decision);
    }
}
