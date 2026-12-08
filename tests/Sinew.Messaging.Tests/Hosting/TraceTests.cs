using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Messaging.Tests.Hosting;

[CollectionDefinition("Tracing", DisableParallelization = true)]
public sealed class TracingSerialization;

/// <summary>Records the activities of the <c>Sinew</c> source (optionally) and of a test source that stands for the caller's own span.</summary>
internal sealed class TraceCapture : IDisposable
{
    private const string CallerName = "Sinew.Tests.Caller";
    private static readonly ActivitySource CallerSource = new(CallerName);

    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<Activity> _stopped = new();

    public TraceCapture(bool listenToSinew = true)
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == CallerName || (listenToSinew && source.Name == "Sinew"),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _stopped.Enqueue,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>Starts the span of the caller, for example the web request that publishes.</summary>
    public static Activity StartCaller() => CallerSource.StartActivity("caller", ActivityKind.Server)
        ?? throw new InvalidOperationException("The caller activity was not recorded.");

    public Activity[] Stopped => _stopped.ToArray();

    public Activity[] InTrace(ActivityTraceId id) => Stopped.Where(a => a.TraceId == id).ToArray();

    public void Dispose() => _listener.Dispose();
}

/// <summary>One trace follows a message from the publisher to the handler, carried in the W3C <c>traceparent</c> header of the envelope.</summary>
[Collection("Tracing")]
public class TraceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string?> StoredTraceparentAsync(SharedInfrastructure shared)
    {
        var rows = await ConsumerHostTests.ClaimAllAsync(shared.Store);
        var row = Assert.Single(rows);
        Assert.True(EnvelopeFormat.TryRead(row.Message.Envelope.Span, out var header, out _));
        return header.Headers.TryGetValue("traceparent", out var value) ? value : null;
    }

    [Fact]
    public async Task Publish_creates_a_producer_span_for_the_destination_and_stores_its_context_in_the_envelope()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.RunRelay = false));
        using var caller = TraceCapture.StartCaller();

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);

        var create = Assert.Single(capture.InTrace(caller.TraceId), a => a.OperationName == "create shipping");
        Assert.Equal(ActivityKind.Producer, create.Kind);
        Assert.Equal(caller.SpanId, create.ParentSpanId);
        Assert.Equal("shipping", create.GetTagItem("messaging.destination.name"));
        Assert.Equal("create", create.GetTagItem("messaging.operation.type"));
        Assert.Equal(create.Id, await StoredTraceparentAsync(shared));
    }

    [Fact]
    public async Task Publish_inside_a_foreign_span_carries_that_span_even_when_nothing_listens_to_Sinew()
    {
        using var capture = new TraceCapture(listenToSinew: false);
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.RunRelay = false));
        using var caller = TraceCapture.StartCaller();

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);

        Assert.DoesNotContain(capture.InTrace(caller.TraceId), a => a.OperationName == "create shipping");
        Assert.Equal(caller.Id, await StoredTraceparentAsync(shared));
    }

    [Fact]
    public async Task Publish_with_no_current_span_stores_no_trace_header()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.RunRelay = false));

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);

        Assert.Null(await StoredTraceparentAsync(shared));
    }

    [Fact]
    public async Task One_trace_follows_a_message_from_publish_through_the_relay_to_the_handler()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        ActivityTraceId? handlerTrace = null;
        shared.Probe.Script = (_, _, _) =>
        {
            handlerTrace = Activity.Current?.TraceId;
            return default;
        };
        await using var app = HostedApp.Create(shared);
        await app.StartAsync(Ct);
        using var caller = TraceCapture.StartCaller();

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        await app.StopAsync(Ct);

        var inTrace = capture.InTrace(caller.TraceId);
        var create = Assert.Single(inTrace, a => a.OperationName == "create shipping");
        var process = Assert.Single(inTrace, a => a.Kind == ActivityKind.Consumer);
        Assert.Equal(create.SpanId, process.ParentSpanId);
        Assert.Equal("process shipping.shipment-booked", process.OperationName);
        Assert.Equal("shipping-consumer", process.GetTagItem("messaging.consumer.group.name"));
        Assert.Equal("success", process.GetTagItem("sinew.outcome"));
        Assert.Equal(caller.TraceId, handlerTrace);
        Assert.Contains(inTrace, a => a.OperationName.StartsWith("dispatch ", StringComparison.Ordinal) && a.ParentSpanId == process.SpanId);

        // The relay runs on its own loop, so its span starts a trace of its own and links back to the span that created the message.
        var send = Assert.Single(capture.Stopped, a => a.OperationName == "send shipping" && a.Links.Any(l => l.Context.TraceId == caller.TraceId));
        Assert.Equal(ActivityKind.Producer, send.Kind);
        Assert.Equal(create.SpanId, Assert.Single(send.Links).Context.SpanId);
        Assert.Equal(1, send.GetTagItem("messaging.batch.message_count"));
    }

    [Fact]
    public async Task Message_a_handler_publishes_continues_the_same_trace()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        shared.Probe.Script = async (evt, facts, ct) => await facts.Dispatcher.PublishAsync(new CustomerNotified(evt.OrderId), ct);
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost());
        var follow = new CollectingSink();
        await using var listener = await shared.Broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "probe", Source = "notifications", MaxInFlight = 1 }, follow, Ct);
        await listener.StartAsync(Ct);
        await app.StartAsync(Ct);
        using var caller = TraceCapture.StartCaller();

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        var delivered = await shared.WithClockAsync(follow.NextAsync());
        await app.StopAsync(Ct);

        Assert.True(delivered.Headers.TryGetValue("traceparent", out var traceparent));
        Assert.True(ActivityContext.TryParse(traceparent, null, out var context));
        Assert.Equal(caller.TraceId, context.TraceId);
    }

    [Fact]
    public async Task Consumer_span_is_an_error_with_the_retry_outcome_when_the_handler_throws()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        shared.Probe.Script = (_, _, _) => throw new InvalidOperationException("boom");
        await using var app = HostedApp.Create(shared);
        await app.StartAsync(Ct);
        using var caller = TraceCapture.StartCaller();

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        await app.StopAsync(Ct);

        var process = capture.InTrace(caller.TraceId).First(a => a.Kind == ActivityKind.Consumer);
        Assert.Equal(ActivityStatusCode.Error, process.Status);
        Assert.Equal("retry", process.GetTagItem("sinew.outcome"));
    }
}
