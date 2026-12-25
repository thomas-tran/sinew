using Azure.Core;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Resources;

namespace Sinew.Hosting.AzureMonitor.Tests.DocSamples;

/// <summary>Samples that the Azure Monitor guide page includes. They are compiled and run by <see cref="AzureMonitorSamplesTests"/>.</summary>
internal static class AzureMonitorSamples
{
    #region azure-monitor
    public static OpenTelemetryBuilder AddShippingTelemetry(IServiceCollection services, TokenCredential credential) =>
        // The connection string comes from the environment variable APPLICATIONINSIGHTS_CONNECTION_STRING.
        services.AddSinewAzureMonitor(exporter =>
            {
                // The identity needs the role Monitoring Metrics Publisher on the Application Insights resource.
                exporter.Credential = credential;
                // By default telemetry that could not be sent waits in files on the local disk.
                exporter.DisableOfflineStorage = true;
            })
            // The name on the application map. Without it every service is called unknown_service.
            .ConfigureResource(resource => resource.AddService("shipping"));
    #endregion azure-monitor
}
