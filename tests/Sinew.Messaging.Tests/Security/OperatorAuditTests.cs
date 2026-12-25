using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sinew.Messaging.Tests.Encryption;
using Sinew.Messaging.Tests.Hosting;
using static Sinew.Messaging.Tests.Lifecycle.ConsumerLifecycleTests;

namespace Sinew.Messaging.Tests.Security;

/// <summary>What an operator tried and what a consumer could not keep both leave a log entry.</summary>
public class OperatorAuditTests
{
    private const string Actor = "ops-7";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(QuarantineService Service, CapturingLogger<QuarantineService> Log, string Id)> ParkOneAsync(ShopHarness shop, bool knownConsumer = true)
    {
        var consumer = Consumer(shop, o => o.QuarantineRejected = true);
        await consumer.OnMessageAsync(Envelope(Placed(shop)), Ct);
        var log = new CapturingLogger<QuarantineService>();
        var service = new QuarantineService(shop.Store, _ => knownConsumer ? consumer : null, new MessagingTelemetry(shop.Meters), log);
        return (service, log, Assert.Single(await service.ListAsync(ct: Ct)).Entry.QuarantineId);
    }

    [Fact]
    public async Task A_replay_that_fails_again_names_the_operator()
    {
        await using var shop = new ShopHarness();
        var (service, log, id) = await ParkOneAsync(shop);

        Assert.Equal(ReplayOutcome.StillFailing, await service.ReplayAsync(id, Actor, Ct));

        Assert.Contains(log.Lines, line => line.Contains(id, StringComparison.Ordinal) && line.Contains(Actor, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("NotFound")]
    [InlineData("NotActive")]
    [InlineData("UnknownConsumer")]
    public async Task A_replay_that_does_nothing_is_logged_with_its_outcome_and_the_operator(string outcome)
    {
        await using var shop = new ShopHarness();
        var (service, log, id) = await ParkOneAsync(shop, knownConsumer: outcome != "UnknownConsumer");
        if (outcome == "NotActive")
        {
            await service.DiscardAsync(id, "someone-else", ct: Ct);
        }

        var result = await service.ReplayAsync(outcome == "NotFound" ? "q-none" : id, Actor, Ct);

        Assert.Equal(outcome, result.ToString());
        Assert.Contains(log.Lines, line => line.Contains(outcome, StringComparison.Ordinal) && line.Contains(Actor, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_discard_that_does_nothing_is_logged_and_an_id_from_a_request_cannot_break_the_line()
    {
        await using var shop = new ShopHarness();
        var (service, log, _) = await ParkOneAsync(shop);

        Assert.False(await service.DiscardAsync("q-none\r\nforged entry", Actor, ct: Ct));

        var line = Assert.Single(log.Lines);
        Assert.Contains(Actor, line, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', line);
    }

    // The quarantine keeps one record per message ID, so a second, different message with a used ID is refused without a copy.
    [Fact]
    public async Task A_rejected_message_whose_id_is_already_quarantined_is_logged_because_it_is_not_kept()
    {
        await using var shop = new ShopHarness();
        var log = new CapturingLogger<MessageConsumer>();
        var consumer = Consumer(shop, o => o.QuarantineRejected = true, log);
        var message = Placed(shop);

        await consumer.OnMessageAsync(Envelope(message), Ct);
        var before = log.Lines.Count(line => line.Contains("already", StringComparison.Ordinal));
        await consumer.OnMessageAsync(Envelope(message), Ct);

        Assert.Equal(0, before);
        Assert.Contains(log.Lines, line => line.Contains("already", StringComparison.Ordinal) && line.Contains("inventory", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task A_subscription_that_would_lose_rejected_messages_is_reported_at_startup(bool quarantine, int warnings)
    {
        await using var shared = new SharedInfrastructure();
        var log = new CapturingLogger<OperatorAuditTests>();
        await using var app = HostedApp.Create(
            shared,
            messaging => messaging.Subscribe("shipping", "keeper", o => o.QuarantineRejected = quarantine),
            services: services => services.AddLogging(logging => logging.AddProvider(new Provider(log))),
            subscribe: false);

        await app.StartAsync(Ct);
        await app.StopAsync(Ct);

        Assert.Equal(warnings, log.Lines.Count(line => line.Contains("keeper", StringComparison.Ordinal) && line.Contains("QuarantineRejected", StringComparison.Ordinal)));
    }

    private sealed class Provider(ILogger logger) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => logger;

        public void Dispose()
        {
        }
    }
}
