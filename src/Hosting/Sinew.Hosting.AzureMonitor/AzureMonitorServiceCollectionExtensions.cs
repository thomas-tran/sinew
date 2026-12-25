using System;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;

namespace Sinew.Hosting.AzureMonitor;

/// <summary>Sends the telemetry of Sinew to Azure Monitor.</summary>
public static class AzureMonitorServiceCollectionExtensions
{
    // The activity source and the meter share it.
    private const string InstrumentationName = "Sinew";

    /// <summary>
    /// Exports the Sinew traces and metrics, and the logs of the application, to Application Insights. The connection string comes from
    /// the environment variable <c>APPLICATIONINSIGHTS_CONNECTION_STRING</c> unless <paramref name="configure"/> sets it, and the host
    /// does not start without one.
    /// </summary>
    /// <remarks>
    /// Set <see cref="AzureMonitorExporterOptions.Credential"/> to sign in with Microsoft Entra ID; the identity needs the role
    /// <c>Monitoring Metrics Publisher</c> on the Application Insights resource. Do not combine this with another Azure Monitor exporter or
    /// distribution in the same application, or every item is sent twice: add the source and the meter named <c>Sinew</c> to that one instead.
    /// Logs are exported whatever the trace sampling decides, unlike the default of the exporter
    /// (<see cref="AzureMonitorExporterOptions.EnableTraceBasedLogsSampler"/>): limit them with log levels.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Sets the connection string, the credential, sampling and offline storage of the exporter.</param>
    /// <returns>The OpenTelemetry builder, to add the instrumentation of ASP.NET Core, HTTP clients or a database driver.</returns>
    public static OpenTelemetryBuilder AddSinewAzureMonitor(this IServiceCollection services, Action<AzureMonitorExporterOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<AzureMonitorExporterOptions>()
            .Validate(
                static options => !string.IsNullOrWhiteSpace(options.ConnectionString),
                "Azure Monitor has no connection string, so no telemetry would arrive. Set the environment variable APPLICATIONINSIGHTS_CONNECTION_STRING, or ConnectionString in AddSinewAzureMonitor.")
            .ValidateOnStart();

        var telemetry = services.AddOpenTelemetry()
            .WithTracing(static tracing => tracing.AddSource(InstrumentationName))
            .WithMetrics(static metrics => metrics.AddMeter(InstrumentationName));
        telemetry.UseAzureMonitorExporter(options =>
        {
            // Exporter 1.10.0 drops the logs of a sampled trace too when the runtime marks its ID as random (ActivityTraceFlags.RandomTraceId),
            // which .NET 10 and later do. Remove this when an exporter update passes the export test without it.
            options.EnableTraceBasedLogsSampler = false;
            configure?.Invoke(options);
        });
        return telemetry;
    }
}
