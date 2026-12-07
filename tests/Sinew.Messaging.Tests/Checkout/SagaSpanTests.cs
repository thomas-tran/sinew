using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging.Tests.Hosting;

namespace Sinew.Messaging.Tests.Checkout;

/// <summary>Each saga step is a span under the process span of the message, tagged with the saga, its correlation and what happened.</summary>
[Collection("Tracing")]
public class SagaSpanTests
{
    private sealed class StubReceived : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }

    private static MessageConsumer Consumer(ShopHarness shop)
    {
        var consumer = new MessageConsumer(shop.Store, shop.Serializer, shop.Stager, shop.Time, new MessageConsumerOptions { Name = "orders" }, shop.Meters);
        new SagaHost(shop.Time, new SagaOptions(), shop.Meters).Add(CheckoutSaga.Definition()).Register(consumer);
        return consumer;
    }

    private static ValueTask<SettlementDecision> Deliver<T>(MessageConsumer consumer, ShopHarness shop, T message)
        where T : notnull
    {
        var serialized = shop.Serializer.Serialize(message);
        return consumer.OnMessageAsync(new IncomingEnvelope
        {
            Headers = CloudEventsHeaders.Write(serialized.Header),
            Payload = serialized.Payload,
            DeliveryCount = 1,
            Received = new StubReceived(),
        }, CancellationToken.None);
    }

    [Fact]
    public async Task A_saga_step_is_a_span_under_the_process_span_with_its_outcome()
    {
        using var capture = new TraceCapture();
        await using var shop = new ShopHarness(contracts: CheckoutContracts.Registry());
        var consumer = Consumer(shop);
        var orderId = Guid.NewGuid();

        await Deliver(consumer, shop, new OrderPlaced(orderId, "SKU-1", 1));
        await Deliver(consumer, shop, new StockReserved(orderId));

        var spans = capture.Stopped.Where(a => a.OperationName == "saga " + CheckoutSaga.Name).OrderBy(a => a.StartTimeUtc).ToArray();
        Assert.Equal(2, spans.Length);
        Assert.Equal("started", spans[0].GetTagItem("sinew.saga.outcome"));
        Assert.Equal("continued", spans[1].GetTagItem("sinew.saga.outcome"));
        Assert.Equal(orderId.ToString("D"), spans[0].GetTagItem("sinew.saga.correlation_id"));
        Assert.Equal("message", spans[0].GetTagItem("sinew.saga.trigger"));
        var parent = capture.Stopped.Single(a => a.SpanId == spans[0].ParentSpanId);
        Assert.StartsWith("process ", parent.OperationName, StringComparison.Ordinal);
    }

}
