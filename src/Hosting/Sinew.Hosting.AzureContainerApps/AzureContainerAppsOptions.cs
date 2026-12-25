using System;

namespace Sinew.Hosting.AzureContainerApps;

/// <summary>What Sinew has to know about the container app it runs in.</summary>
public sealed class AzureContainerAppsOptions
{
    /// <summary>
    /// The time between the stop signal and the kill: <c>terminationGracePeriodSeconds</c> of the container app template. The application
    /// cannot read that setting, so set the same value here when you change it. At least 10 seconds. Default 30 seconds, as in Container Apps.
    /// </summary>
    public TimeSpan TerminationGracePeriod { get; set; } = TimeSpan.FromSeconds(30);
}
