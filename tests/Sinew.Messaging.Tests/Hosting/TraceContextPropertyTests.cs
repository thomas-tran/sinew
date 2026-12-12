using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Transport.InMemory;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>SG-13: the trace context travels in a broker property whose name the adopter chooses, whatever the wire profile.</summary>
[Collection("Tracing")]
public class TraceContextPropertyTests
{
    private const string Property = "Diagnostic-Id";

    private sealed class StubReceived : IReceivedMessage
    {
        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct) => default;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Action<SinewMessagingBuilder> Configured(string? state = "tracestate") =>
        messaging => messaging.ConfigureTraceContext(o =>
        {
            o.TraceParentProperty = Property;
            o.TraceStateProperty = state;
        });

    private static async Task<CollectingSink> ListenAsync(SharedInfrastructure shared)
    {
        var sink = new CollectingSink();
        var receiver = await shared.Broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "probe", Source = "shipping", MaxInFlight = 1 }, sink, Ct);
        await receiver.StartAsync(Ct);
        return sink;
    }

    private static EnvelopeHeader Header(IReadOnlyDictionary<string, string>? headers = null) => new()
    {
        Id = "msg-1",
        Source = "/services/shipping",
        Contract = new ContractKey("shipping.shipment-booked", 1),
        Time = DateTimeOffset.UnixEpoch,
        ContentType = "application/json",
        Headers = headers ?? new Dictionary<string, string>(),
    };

    private static TraceContextProfile Wrapped(string? state = "tracestate")
    {
        var options = new TraceContextOptions { TraceParentProperty = Property, TraceStateProperty = state };
        return new TraceContextProfile(CloudEventsWireProfile.Instance, options);
    }

    [Fact]
    public async Task The_relay_sends_the_trace_context_in_the_configured_property_and_not_in_traceparent()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, Configured(), subscribe: false);
        var sink = await ListenAsync(shared);
        await app.StartAsync(Ct);
        using var caller = TraceCapture.StartCaller();

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        var delivered = await shared.WithClockAsync(sink.NextAsync());
        await app.StopAsync(Ct);

        var create = Assert.Single(capture.InTrace(caller.TraceId), a => a.OperationName == "create shipping");
        Assert.Equal(create.Id, delivered.Headers[Property]);
        Assert.DoesNotContain("traceparent", delivered.Headers.Keys);
    }

    [Fact]
    public async Task The_stored_envelope_keeps_traceparent_so_changing_the_property_does_not_strand_rows_already_staged()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, m =>
        {
            Configured()(m);
            m.UseHost(host => host.RunRelay = false);
        });
        using var caller = TraceCapture.StartCaller();

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);

        var row = Assert.Single(await ConsumerHostTests.ClaimAllAsync(shared.Store));
        Assert.True(EnvelopeFormat.TryRead(row.Message.Envelope.Span, out var header, out _));
        Assert.True(header.Headers.ContainsKey("traceparent"));
        Assert.DoesNotContain(Property, header.Headers.Keys);
    }

    [Fact]
    public async Task The_trace_state_goes_to_its_own_property_and_is_dropped_when_none_is_configured()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        await using var kept = HostedApp.Create(shared, Configured(state: "Diagnostic-State"), subscribe: false);
        var sink = await ListenAsync(shared);
        await kept.StartAsync(Ct);
        using var caller = TraceCapture.StartCaller();
        caller.TraceStateString = "vendor=1";

        await kept.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        var delivered = await shared.WithClockAsync(sink.NextAsync());
        await kept.StopAsync(Ct);

        Assert.Equal("vendor=1", delivered.Headers["Diagnostic-State"]);
        Assert.DoesNotContain("tracestate", delivered.Headers.Keys);
    }

    [Fact]
    public async Task No_trace_state_property_means_the_trace_state_is_not_sent()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, Configured(state: null), subscribe: false);
        var sink = await ListenAsync(shared);
        await app.StartAsync(Ct);
        using var caller = TraceCapture.StartCaller();
        caller.TraceStateString = "vendor=1";

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        var delivered = await shared.WithClockAsync(sink.NextAsync());
        await app.StopAsync(Ct);

        Assert.Contains(Property, delivered.Headers.Keys);
        Assert.DoesNotContain("tracestate", delivered.Headers.Keys);
        Assert.DoesNotContain(delivered.Headers.Keys, key => key.Contains("state", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_consumer_continues_the_trace_from_the_configured_property()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, Configured());
        await app.StartAsync(Ct);
        using var caller = TraceCapture.StartCaller();

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        await app.StopAsync(Ct);

        var inTrace = capture.InTrace(caller.TraceId);
        var create = Assert.Single(inTrace, a => a.OperationName == "create shipping");
        var process = Assert.Single(inTrace, a => a.Kind == ActivityKind.Consumer);
        Assert.Equal(create.SpanId, process.ParentSpanId);
    }

    [Fact]
    public async Task The_relay_span_still_links_to_the_span_that_created_the_message()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, Configured(), subscribe: false);
        var sink = await ListenAsync(shared);
        await app.StartAsync(Ct);
        using var caller = TraceCapture.StartCaller();

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(sink.NextAsync());
        await app.StopAsync(Ct);

        var create = Assert.Single(capture.InTrace(caller.TraceId), a => a.OperationName == "create shipping");
        var send = Assert.Single(capture.Stopped, a => a.OperationName == "send shipping" && a.Links.Any(l => l.Context.TraceId == caller.TraceId));
        Assert.Equal(create.SpanId, Assert.Single(send.Links).Context.SpanId);
    }

    [Fact]
    public async Task A_direct_publish_uses_the_configured_property()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, m =>
        {
            Configured()(m);
            m.UseHost(host => host.RunRelay = false);
        }, subscribe: false);
        var sink = await ListenAsync(shared);
        using var caller = TraceCapture.StartCaller();
        await using var scope = app.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));

        await scope.ServiceProvider.GetRequiredService<IDirectPublisher>().PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), ct: Ct);

        var delivered = await sink.NextAsync();
        var publish = Assert.Single(capture.InTrace(caller.TraceId), a => a.OperationName == "publish shipping");
        Assert.Equal(publish.Id, delivered.Headers[Property]);
    }

    [Fact]
    public void A_received_message_exposes_the_context_as_traceparent_and_not_under_the_configured_name()
    {
        var profile = Wrapped();
        var header = Header(new Dictionary<string, string> { ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", ["tracestate"] = "vendor=1" });
        var wire = profile.Write(header, ReadOnlyMemory<byte>.Empty);

        var read = profile.TryRead(new IncomingEnvelope { Headers = wire.Headers, Payload = ReadOnlyMemory<byte>.Empty, Received = new StubReceived() }, out var received, out var failure);

        Assert.True(read, failure);
        Assert.NotNull(received);
        Assert.Equal("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", received.Header.Headers["traceparent"]);
        Assert.Equal("vendor=1", received.Header.Headers["tracestate"]);
        Assert.DoesNotContain(Property, received.Header.Headers.Keys);
    }

    [Fact]
    public void A_message_that_already_writes_the_configured_name_for_another_value_is_refused()
    {
        var profile = Wrapped();
        var header = Header(new Dictionary<string, string> { [Property] = "mine", ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" });

        var problem = profile.Validate(header, ReadOnlyMemory<byte>.Empty);

        Assert.NotNull(problem);
        Assert.Contains(Property, problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Staging_a_message_with_a_header_named_like_the_trace_property_is_refused_and_stages_nothing()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, Configured(), subscribe: false);
        var stager = app.Services.GetRequiredService<MessageStager>();
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await stager.StageAsync(
                transaction,
                new ShipmentBooked(Guid.NewGuid(), "post"),
                new StageOptions { Headers = new Dictionary<string, string> { [Property] = "mine" } },
                Ct));

        Assert.Contains(Property, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_trace_context_callback_runs_once_however_many_settings_are_read_from_it()
    {
        var calls = 0;
        var services = new ServiceCollection().AddSingleton<TimeProvider>(TimeProvider.System).AddSinew();

        services.AddSinewMessaging(m =>
        {
            m.UseInMemoryStore();
            m.UseInMemoryTransport();
            m.ConfigureTraceContext(o =>
            {
                calls++;
                o.PropagateBaggage = true;
                o.TraceParentProperty = Property;
            });
        });

        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("", "tracestate")]
    [InlineData(" ", "tracestate")]
    [InlineData("traceparent", "")]
    [InlineData("same", "same")]
    public void Invalid_property_names_fail_at_registration(string parent, string state)
    {
        var services = new ServiceCollection().AddSingleton<TimeProvider>(TimeProvider.System).AddSinew();

        Assert.ThrowsAny<ArgumentException>(() => services.AddSinewMessaging(m =>
        {
            m.UseInMemoryStore();
            m.UseInMemoryTransport();
            m.ConfigureTraceContext(o =>
            {
                o.TraceParentProperty = parent;
                o.TraceStateProperty = state;
            });
        }));
    }
}
