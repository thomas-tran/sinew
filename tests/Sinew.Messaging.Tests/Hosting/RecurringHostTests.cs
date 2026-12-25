using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>Recurring schedules run by the consumer host.</summary>
public class RecurringHostTests
{
    private static readonly ShipmentBooked Nightly = new(Guid.Parse("00000000-0000-0000-0000-0000000000a1"), "nightly");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HostedApp App(SharedInfrastructure shared, bool? run, IMessageKeyProvider? keys = null) =>
        HostedApp.Create(shared, messaging =>
        {
            messaging.Recurring("nightly", RecurringSchedule.Every(TimeSpan.FromHours(1)), Nightly);
            messaging.UseHost(host =>
            {
                if (run is { } value)
                {
                    host.RunRecurring = value;
                }
            });
        }, shipmentKeys: keys);

    [Fact]
    public async Task Each_due_occurrence_reaches_the_handler_when_the_host_runs_the_schedules()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = App(shared, run: true);
        await app.StartAsync(Ct);

        await shared.WithClockAsync(() => shared.Probe.Completed.Count == 2, TimeSpan.FromMinutes(1));
        await app.StopAsync(Ct);

        Assert.All(shared.Probe.Completed, id => Assert.Equal(Nightly.OrderId, id));
    }

    [Fact]
    public async Task An_encrypted_message_reaches_the_handler_when_the_host_runs_the_schedules()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = App(shared, run: true, new StaticMessageKeyProvider(MessageKey.Generate("k1")));
        await app.StartAsync(Ct);

        await shared.WithClockAsync(() => shared.Broker.Settlements.Count == 1, TimeSpan.FromMinutes(1));
        await app.StopAsync(Ct);

        Assert.Equal(Nightly.OrderId, Assert.Single(shared.Probe.Completed));
        Assert.Equal("k1", shared.Broker.Settlements[0].Headers["ce_sinewenckeyid"]);
    }

    [Fact]
    public async Task Two_hosts_that_share_a_store_send_an_occurrence_once()
    {
        await using var shared = new SharedInfrastructure();
        await using var first = App(shared, run: true);
        await using var second = App(shared, run: true);
        await first.StartAsync(Ct);
        await second.StartAsync(Ct);

        await shared.WithClockAsync(() => shared.Probe.Completed.Count >= 3, TimeSpan.FromMinutes(1));
        var hours = (int)(shared.Time.GetUtcNow() - shared.Time.Start).TotalHours;
        await first.StopAsync(Ct);
        await second.StopAsync(Ct);

        Assert.InRange(shared.Probe.Completed.Count, 3, hours);
    }

    [Fact]
    public async Task The_host_does_not_run_the_schedules_unless_asked()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = App(shared, run: null);
        await app.StartAsync(Ct);

        var until = shared.Time.GetUtcNow() + TimeSpan.FromHours(3);
        await shared.WithClockAsync(() => shared.Time.GetUtcNow() >= until, TimeSpan.FromMinutes(1));
        await app.StopAsync(Ct);

        Assert.Empty(shared.Probe.Entered);
    }

    [Fact]
    public async Task A_schedule_whose_message_has_no_contract_fails_the_host_start()
    {
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(shared, messaging =>
        {
            messaging.Recurring("unregistered", RecurringSchedule.Every(TimeSpan.FromHours(1)), new UnregisteredReport());
            messaging.UseHost(host => host.RunRecurring = true);
        });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync(Ct));

        Assert.Contains("'unregistered'", failure.Message);
    }

    private sealed record UnregisteredReport;
}
