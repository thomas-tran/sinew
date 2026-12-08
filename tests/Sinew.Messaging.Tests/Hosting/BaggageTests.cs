using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>W3C baggage crosses the broker only when the service opts in, and a handler then sees it on its own activity.</summary>
[Collection("Tracing")]
public class BaggageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<IReadOnlyDictionary<string, string>> StoredHeadersAsync(SharedInfrastructure shared)
    {
        var rows = await ConsumerHostTests.ClaimAllAsync(shared.Store);
        var row = Assert.Single(rows);
        Assert.True(EnvelopeFormat.TryRead(row.Message.Envelope.Span, out var header, out _));
        return header.Headers;
    }

    [Fact]
    public async Task Baggage_is_not_sent_unless_the_service_opts_in()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.RunRelay = false));
        using var caller = TraceCapture.StartCaller();
        caller.AddBaggage("tenant-region", "eu");

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);

        Assert.DoesNotContain("baggage", (await StoredHeadersAsync(shared)).Keys);
    }

    [Fact]
    public async Task Baggage_of_the_caller_is_stored_in_the_envelope_when_enabled()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, messaging =>
        {
            messaging.UseHost(host => host.RunRelay = false);
            messaging.ConfigureTraceContext(options => options.PropagateBaggage = true);
        });
        using var caller = TraceCapture.StartCaller();
        caller.AddBaggage("tenant-region", "eu west");
        caller.AddBaggage("plan", "gold");

        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);

        var headers = await StoredHeadersAsync(shared);
        // Activity lists the newest baggage first; W3C gives order no meaning.
        Assert.Equal(["plan=gold", "tenant-region=eu%20west"], headers["baggage"].Split(',').Order().ToArray());
    }

    [Fact]
    public async Task A_handler_sees_the_baggage_of_the_publisher_when_enabled()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        IReadOnlyList<KeyValuePair<string, string?>> seen = [];
        shared.Probe.Script = (_, _, _) =>
        {
            seen = [.. Activity.Current!.Baggage];
            return default;
        };
        await using var app = HostedApp.Create(shared, messaging => messaging.ConfigureTraceContext(options => options.PropagateBaggage = true));
        await app.StartAsync(Ct);
        using (var caller = TraceCapture.StartCaller())
        {
            caller.AddBaggage("tenant-region", "eu west");
            await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        }

        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        await app.StopAsync(Ct);

        Assert.Contains(new KeyValuePair<string, string?>("tenant-region", "eu west"), seen);
    }

    [Fact]
    public async Task A_handler_sees_no_baggage_when_the_consumer_did_not_opt_in()
    {
        using var capture = new TraceCapture();
        await using var shared = new SharedInfrastructure();
        IReadOnlyList<KeyValuePair<string, string?>> seen = [];
        shared.Probe.Script = (_, _, _) =>
        {
            seen = [.. Activity.Current!.Baggage];
            return default;
        };
        await using var app = HostedApp.Create(shared);
        await app.StartAsync(Ct);
        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);

        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        await app.StopAsync(Ct);

        Assert.Empty(seen);
    }

    [Fact]
    public void Baggage_beyond_the_size_limit_is_dropped_whole_members_at_a_time()
    {
        using var capture = new TraceCapture();
        using var caller = TraceCapture.StartCaller();
        for (var i = 0; i < 400; i++)
        {
            caller.AddBaggage("k" + i, new string('v', 40));
        }

        var header = MessagingActivities.CurrentBaggage();

        Assert.NotNull(header);
        Assert.True(header.Length <= 8192);
        Assert.All(header.Split(','), member => Assert.Contains('=', member));
    }
}
