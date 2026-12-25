using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew.Messaging;

namespace Sinew.Hosting.AzureContainerApps;

/// <summary>Runs the messaging host the way Azure Container Apps starts, names and stops a replica.</summary>
public static class AzureContainerAppsMessagingExtensions
{
    private const string ReplicaNameVariable = "CONTAINER_APP_REPLICA_NAME";

    private static readonly TimeSpan MinimumGracePeriod = TimeSpan.FromSeconds(10);

    // What the process keeps after the host gave up waiting, and what the host keeps after messaging has drained.
    private static readonly TimeSpan ExitReserve = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HostReserve = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Runs the relay and the receivers in this host, and stops them inside the termination grace period: the messages in flight get what is
    /// left of it after five seconds, then they are cancelled and the broker delivers them again. The relay is named after its replica, so
    /// its log entries and leases can be traced to one. Also registers the check that <c>MapSinewProbes</c> reports as readiness.
    /// </summary>
    /// <remarks>It calls <see cref="SinewMessagingBuilder.UseHost"/> and sets <see cref="HostOptions.ShutdownTimeout"/>. A value you set after this call wins.</remarks>
    /// <param name="builder">The messaging builder.</param>
    /// <param name="configure">Sets the grace period when the container app does not use the default.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The grace period is shorter than 10 seconds.</exception>
    public static SinewMessagingBuilder UseAzureContainerApps(this SinewMessagingBuilder builder, Action<AzureContainerAppsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new AzureContainerAppsOptions();
        configure?.Invoke(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.TerminationGracePeriod, MinimumGracePeriod, nameof(AzureContainerAppsOptions.TerminationGracePeriod));

        var hostTimeout = options.TerminationGracePeriod - ExitReserve;
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = hostTimeout);
        builder.UseHost(host => host.ShutdownTimeout = hostTimeout - HostReserve);

        if (Environment.GetEnvironmentVariable(ReplicaNameVariable) is { Length: > 0 } replica)
        {
            // Two containers of one replica share its name, and two relays with one name would both believe they hold a lease.
            var instance = $"{replica}-{Guid.NewGuid().ToString("N")[..8]}";
            builder.ConfigureRelay(relay => relay.Instance = instance);
        }

        builder.Services.AddHealthChecks().AddCheck<MessageStoreHealthCheck>(Probes.StoreCheck, tags: [Probes.ReadyTag]);
        return builder;
    }
}
