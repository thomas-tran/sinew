using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Sinew.Testing;

namespace Sinew.Hosting.AzureMonitor.Tests;

[Access(Callers = CallerKinds.User)]
public sealed record CountStock(string Sku) : IQuery<int>;

public sealed partial class CountStockHandler(ILogger<CountStockHandler> logger) : IQueryHandler<CountStock, int>
{
    public ValueTask<int> HandleAsync(CountStock query, CancellationToken ct)
    {
        Counted(logger);
        return new(7);
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Stock was counted.")]
    private static partial void Counted(ILogger logger);
}

/// <summary>Runs against a local stand-in for the ingestion endpoint. It accepts everything, so it proves what is sent, not what Azure does with it.</summary>
public sealed class AzureMonitorExportTests
{
    private const string Variable = "APPLICATIONINSIGHTS_CONNECTION_STRING";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The exporter reports its own usage to Microsoft unless this is set before it is first used.
    [ModuleInitializer]
    internal static void DoNotCallMicrosoft() => Environment.SetEnvironmentVariable("APPLICATIONINSIGHTS_STATSBEAT_DISABLED", "true");

    private static IHost Build(Action<AzureMonitorExporterOptions>? configure)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSinew().AddAzureMonitorTestsModule();
        builder.Services.AddSinewAzureMonitor(configure);
        return builder.Build();
    }

    [Fact]
    public async Task A_dispatch_arrives_as_a_trace_a_metric_and_the_log_of_its_handler()
    {
        using var ingestion = new Ingestion();
        using var host = Build(options =>
        {
            options.ConnectionString = ingestion.ConnectionString;
            options.EnableLiveMetrics = false;
            options.DisableOfflineStorage = true;
            options.TracesPerSecond = null;
            options.SamplingRatio = 1;
        });
        await host.StartAsync(Ct);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(TestCaller.User("u-1"));
            await scope.ServiceProvider.GetRequiredService<IDispatcher>().SendAsync(new CountStock("SKU-1"), Ct);
        }

        host.Services.GetRequiredService<TracerProvider>().ForceFlush();
        host.Services.GetRequiredService<MeterProvider>().ForceFlush();
        host.Services.GetRequiredService<LoggerProvider>().ForceFlush();
        await host.StopAsync(Ct);
        host.Dispose();

        Assert.Contains("dispatch Sinew.Hosting.AzureMonitor.Tests.CountStock", ingestion.Received, StringComparison.Ordinal);
        Assert.Contains("sinew.dispatch.duration", ingestion.Received, StringComparison.Ordinal);
        Assert.Contains("Stock was counted.", ingestion.Received, StringComparison.Ordinal);
        Assert.DoesNotContain("u-1", ingestion.Received, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_connection_string_the_host_does_not_start_and_says_what_to_set()
    {
        Assert.Null(Environment.GetEnvironmentVariable(Variable));
        using var host = Build(configure: null);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync(Ct));

        Assert.Contains(Variable, failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Accepts track requests on a free local port and keeps what they carried.</summary>
    private sealed class Ingestion : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly ConcurrentQueue<string> _bodies = new();

        public Ingestion()
        {
            var port = FreePort();
            _listener.Prefixes.Add($"http://localhost:{port}/");
            _listener.Start();
            ConnectionString = $"InstrumentationKey={Guid.NewGuid()};IngestionEndpoint=http://localhost:{port}/";
            _ = AcceptAsync();
        }

        public string ConnectionString { get; }

        public string Received => string.Concat(_bodies);

        public void Dispose() => _listener.Close();

        private static int FreePort()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var context = await _listener.GetContextAsync();
                    var gzip = context.Request.Headers["Content-Encoding"] == "gzip";
                    await using var body = gzip ? new GZipStream(context.Request.InputStream, CompressionMode.Decompress) : context.Request.InputStream;
                    using var reader = new StreamReader(body, Encoding.UTF8);
                    var text = await reader.ReadToEndAsync();
                    _bodies.Enqueue(text);
                    var items = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes($"{{\"itemsReceived\":{items},\"itemsAccepted\":{items},\"errors\":[]}}"));
                    context.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                // The test is over.
            }
        }
    }
}
