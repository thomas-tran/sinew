using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Sinew.Messaging;

/// <summary>
/// Runs the recurring schedules for the life of the host. A schedule that can never be staged fails the start. A store without recurring
/// support is only known once the store answers, so it ends the loop with an error, which stops the host by default.
/// </summary>
internal sealed class RecurringHostedService(RecurringScheduler scheduler) : BackgroundService
{
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        scheduler.RequireUsableDefinitions();
        return base.StartAsync(cancellationToken);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => scheduler.RunAsync(stoppingToken);
}
