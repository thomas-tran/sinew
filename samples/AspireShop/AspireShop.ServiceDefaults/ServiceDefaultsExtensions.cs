using System;
using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace AspireShop.ServiceDefaults;

public static class ServiceDefaultsExtensions
{
    /// <summary>The tag that marks a health check as a liveness check: it says the process runs, not that its dependencies work.</summary>
    public const string LivenessTag = "live";

    // #region service-defaults
    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.ConfigureOpenTelemetry();

        // Liveness is a check of its own so that a restart is not asked for when only a dependency is down.
        builder.Services.AddHealthChecks().AddCheck("self", () => HealthCheckResult.Healthy(), [LivenessTag]);
        return builder;
    }

    public static TBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                // Sinew's instruments (sinew.outbox.*, sinew.consumer.*, sinew.saga.*, sinew.retention.*) are on the meter named "Sinew".
                .AddMeter("Sinew")
                // Npgsql publishes connection pool and command metrics itself; no extra package is needed to listen.
                .AddMeter("Npgsql"))
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation(options =>
                    // Probes would fill the trace list with one span per second.
                    options.Filter = context => !context.Request.Path.StartsWithSegments("/health", StringComparison.Ordinal)
                        && !context.Request.Path.StartsWithSegments("/alive", StringComparison.Ordinal))
                .AddHttpClientInstrumentation()
                // The messaging spans (create, publish, process, settle, saga) come from the activity source named "Sinew".
                .AddSource("Sinew")
                .AddSource("Npgsql")
                .SetSampler(new ParentBasedSampler(new DropBackgroundClientSpans())));

        // The AppHost sets OTEL_EXPORTER_OTLP_ENDPOINT for every project it starts. Outside the AppHost the variable is absent and nothing is exported.
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        return builder;
    }

    // The relay and the receivers poll PostgreSQL and the queue every second or so. Each poll is a client span with no parent, so it
    // would be a trace of its own: hundreds a minute, enough to push the trace of an order out of the dashboard. A client span that
    // belongs to a request or a message has a parent and is kept.
    private sealed class DropBackgroundClientSpans : Sampler
    {
        public override SamplingResult ShouldSample(in SamplingParameters samplingParameters) =>
            new(samplingParameters.Kind == ActivityKind.Client ? SamplingDecision.Drop : SamplingDecision.RecordAndSample);
    }

    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        // /health is readiness: every registered check, including the Sinew relay, store and receiver checks.
        // /alive is liveness: only the checks tagged "live". Both are mapped in Development only, because they are for the AppHost,
        // and a deployment should decide for itself who may call them.
        if (app.Environment.IsDevelopment())
        {
            app.MapHealthChecks("/health");
            app.MapHealthChecks("/alive", new HealthCheckOptions { Predicate = check => check.Tags.Contains(LivenessTag) });
        }

        return app;
    }
    // #endregion service-defaults
}
