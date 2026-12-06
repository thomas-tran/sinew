using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>SG-13: spans carry the identifiers an operator searches by (message, correlation, business key, producer, delivery count).</summary>
[Collection("Tracing")]
public class TraceTagTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StageOptions Identified() => new()
    {
        MessageId = "msg-1",
        CorrelationId = "corr-1",
        BusinessKey = new BusinessKey("Case", "C-9"),
    };

    private static async Task StageAsync(HostedApp app, ShipmentBooked evt, StageOptions options)
    {
        var stager = app.Services.GetRequiredService<MessageStager>();
        await using var transaction = await app.Store.BeginTransactionAsync(Ct);
        await stager.StageAsync(transaction, evt, options, Ct);
        await transaction.CommitAsync(Ct);
    }

    private static async Task DirectPublishAsync(HostedApp app, ShipmentBooked evt, StageOptions options)
    {
        await using var scope = app.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));
        await scope.ServiceProvider.GetRequiredService<IDirectPublisher>().PublishAsync(evt, options, Ct);
    }

    private static void AssertIdentifiers(Activity span)
    {
        Assert.Equal("msg-1", span.GetTagItem("messaging.message.id"));
        Assert.Equal("corr-1", span.GetTagItem("messaging.message.conversation_id"));
        Assert.Equal("Case", span.GetTagItem("sinew.business_key.name"));
        Assert.Equal("C-9", span.GetTagItem("sinew.business_key.value"));
        Assert.Equal("/services/shipping", span.GetTagItem("sinew.producer"));
    }

    [Fact]
    public async Task Create_span_carries_message_correlation_business_key_and_producer()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.RunRelay = false));
        using var caller = TraceCapture.StartCaller();

        await StageAsync(app, new ShipmentBooked(Guid.NewGuid(), "post"), Identified());

        AssertIdentifiers(Assert.Single(capture.InTrace(caller.TraceId), a => a.OperationName == "create shipping"));
    }

    [Fact]
    public async Task Publish_span_of_a_direct_publish_carries_message_correlation_business_key_and_producer()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.RunReceivers = false), subscribe: false);
        using var caller = TraceCapture.StartCaller();

        await DirectPublishAsync(app, new ShipmentBooked(Guid.NewGuid(), "post"), Identified());

        AssertIdentifiers(Assert.Single(capture.InTrace(caller.TraceId), a => a.OperationName == "publish shipping"));
    }

    [Fact]
    public async Task Process_span_carries_message_correlation_business_key_producer_and_delivery_count()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.RunRelay = false));
        await app.StartAsync(Ct);
        using var caller = TraceCapture.StartCaller();

        await DirectPublishAsync(app, new ShipmentBooked(Guid.NewGuid(), "post"), Identified());
        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        await app.StopAsync(Ct);

        var process = Assert.Single(capture.InTrace(caller.TraceId), a => a.Kind == ActivityKind.Consumer);
        AssertIdentifiers(process);
        Assert.Equal(1, process.GetTagItem("sinew.attempt"));
    }

    [Fact]
    public void Process_span_reports_the_delivery_count_of_a_redelivery()
    {
        using var capture = new TraceCapture();
        var header = new EnvelopeHeader
        {
            Id = "msg-1",
            CorrelationId = "corr-3",
            Source = "/services/shipping",
            Contract = new ContractKey("shipping.shipment-booked", 1),
            Time = DateTimeOffset.UnixEpoch,
            ContentType = "application/json",
        };

        using (MessagingActivities.StartProcess("c", new Dictionary<string, string>(), header, deliveryCount: 3))
        {
        }

        var process = Assert.Single(capture.Stopped, a => a.Kind == ActivityKind.Consumer);
        Assert.Equal(3, process.GetTagItem("sinew.attempt"));
        Assert.Equal("corr-3", process.GetTagItem("messaging.message.conversation_id"));
    }

    [Fact]
    public void Process_span_of_a_message_without_a_business_key_has_no_business_key_tags()
    {
        using var capture = new TraceCapture();
        var header = new EnvelopeHeader
        {
            Id = "msg-1",
            Source = "partner",
            Contract = new ContractKey("shipping.shipment-booked", 1),
            Time = DateTimeOffset.UnixEpoch,
            ContentType = "application/json",
        };

        using (MessagingActivities.StartProcess("c", new Dictionary<string, string>(), header, deliveryCount: 1))
        {
        }

        var process = Assert.Single(capture.Stopped, a => a.Kind == ActivityKind.Consumer);
        Assert.Null(process.GetTagItem("sinew.business_key.name"));
        Assert.Null(process.GetTagItem("messaging.message.conversation_id"));
        Assert.Equal("partner", process.GetTagItem("sinew.producer"));
    }
}
