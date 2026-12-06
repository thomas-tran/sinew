using System.Threading;
using System.Threading.Tasks;
using DocSamples.GenericHandlers;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.Testing;

namespace DocSamples.Tests;

public class GenericHandlersTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ValueTask<TestHost> StartAsync() =>
        TestHost.StartAsync(
            s => s.AddDocSamplesModule(),
            services: s => s.AddSingleton<EntityStore>().AddSingleton<AuditLog>());

    // #region test-generic-handlers
    [Fact]
    public async Task One_generic_handler_serves_each_closed_message_written_in_the_project()
    {
        await using var host = await StartAsync();

        var lamp = await host.SendAsync(Entities.RegisterLamp("LAMP-01"), ct: Ct);
        var kettle = await host.SendAsync(Entities.RegisterKettle("KETTLE-02"), ct: Ct);
        var loaded = await host.SendAsync(Entities.LoadLamp("LAMP-01"), ct: Ct);

        Assert.Equal(["Lamp:LAMP-01", "Kettle:KETTLE-02"], new[] { lamp, kettle });
        Assert.Equal(new Lamp("LAMP-01"), loaded);
    }
    // #endregion test-generic-handlers

    [Fact]
    public async Task A_generic_event_handler_runs_for_the_closed_event()
    {
        await using var host = await StartAsync();

        await host.PublishAsync(Entities.LampRegistered("LAMP-01"), ct: Ct);

        Assert.Equal(new Lamp("LAMP-01"), host.Services.GetRequiredService<EntityStore>().Find("LAMP-01"));
    }

    [Fact]
    public async Task A_handler_written_for_a_bare_type_parameter_runs_for_the_events_that_satisfy_its_constraint()
    {
        await using var host = await StartAsync();

        await host.PublishAsync(new LampDiscontinued("LAMP-01"), ct: Ct);

        Assert.Equal(["LampDiscontinued"], host.Services.GetRequiredService<AuditLog>().Entries);
    }
}
