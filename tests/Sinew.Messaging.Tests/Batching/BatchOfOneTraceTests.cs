using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sinew.Messaging.Tests.Hosting;
using static Sinew.Messaging.Tests.Lifecycle.ConsumerLifecycleTests;

namespace Sinew.Messaging.Tests.Batching;

/// <summary>A message for a batch handler delivered on its own (a replay, a trigger) is tagged like the single-message path tags it.</summary>
[Collection("Tracing")]
public class BatchOfOneTraceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_redelivered_message_for_a_batch_handler_is_tagged_duplicate_on_its_span()
    {
        using var capture = new TraceCapture();
        await using var shop = new ShopHarness();
        var consumer = Consumer(shop, null, null).HandleBatch<OrderPlaced>((_, _) => default);
        var message = shop.Serializer.Serialize(new OrderPlaced(Guid.NewGuid(), "SKU-1", 1));

        await consumer.OnMessageAsync(Envelope(message, 1), Ct);
        await consumer.OnMessageAsync(Envelope(message, 2), Ct);

        var outcomes = capture.Stopped
            .Where(a => a.Kind == ActivityKind.Consumer)
            .Select(a => a.GetTagItem("sinew.outcome"))
            .ToArray();
        Assert.Equal(["success", "duplicate"], outcomes);
    }
}
