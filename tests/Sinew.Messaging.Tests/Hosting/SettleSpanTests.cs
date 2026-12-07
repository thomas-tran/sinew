using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>The broker call that settles a message is a span in the message's trace, started by the transport.</summary>
[Collection("Tracing")]
public class SettleSpanTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Settling_a_handled_message_is_a_span_in_the_trace_of_the_publisher()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared);
        await app.StartAsync(Ct);
        ActivityTraceId trace;
        using (var caller = TraceCapture.StartCaller())
        {
            trace = caller.TraceId;
            await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        }

        await shared.WithClockAsync(() => capture.InTrace(trace).Any(a => a.OperationName.StartsWith("settle ", StringComparison.Ordinal)));
        await app.StopAsync(Ct);

        var settle = capture.InTrace(trace).First(a => a.OperationName.StartsWith("settle ", StringComparison.Ordinal));
        Assert.Equal("settle", settle.GetTagItem("messaging.operation.type"));
        Assert.Equal("complete", settle.GetTagItem("sinew.settlement"));
        Assert.Equal(ActivityKind.Consumer, settle.Kind);
    }

    [Fact]
    public void No_span_is_started_without_a_listener()
    {
        var headers = new System.Collections.Generic.Dictionary<string, string>();

        Assert.Null(TransportActivities.StartSettle("orders", headers, SettlementKind.Complete));
    }
}
