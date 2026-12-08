using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>
/// <see cref="SubscriptionSinks"/> gives a host that does not run receivers (an Azure Functions worker, a test) the same consumer a
/// receiver would have been given for a subscription: one pipeline, whoever delivers the message.
/// </summary>
public class SubscriptionSinksTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_sink_of_a_subscription_runs_the_handlers_of_its_destination()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, messaging => messaging.UseHost(host => host.RunReceivers = false));
        var tap = new CollectingSink();
        var receiver = await shared.Broker.CreateReceiverAsync(
            new SubscriptionDescriptor { Subscription = "tap", Source = "shipping", MaxInFlight = 1 }, tap, Ct);
        await receiver.StartAsync(Ct);
        await app.StartAsync(Ct);
        await app.PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), Ct);
        await shared.WithClockAsync(() => tap.Deliveries.Count == 1);
        await app.StopAsync(Ct);

        var sink = app.Services.GetRequiredService<SubscriptionSinks>().For("shipping-consumer");
        var decision = await sink.OnMessageAsync(tap.Deliveries.Single(), Ct);

        Assert.Equal(SettlementKind.Complete, decision.Kind);
        Assert.Single(shared.Probe.Completed);
        await receiver.DisposeAsync();
    }

    [Fact]
    public async Task The_same_sink_is_returned_for_the_same_consumer()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared);
        var sinks = app.Services.GetRequiredService<SubscriptionSinks>();

        Assert.Same(sinks.For("shipping-consumer"), sinks.For("shipping-consumer"));
    }

    [Fact]
    public async Task An_unknown_consumer_name_fails_and_lists_the_declared_ones()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared);
        var sinks = app.Services.GetRequiredService<SubscriptionSinks>();

        var failure = Assert.Throws<ArgumentException>(() => sinks.For("nobody"));

        Assert.Contains("nobody", failure.Message, StringComparison.Ordinal);
        Assert.Contains("shipping-consumer", failure.Message, StringComparison.Ordinal);
    }
}
