using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sinew.Messaging.Tests.Publishing;

namespace Sinew.Messaging.Tests.Hosting;

/// <summary>Records, for every log entry, the key-value pairs of the scopes that were open when it was written.</summary>
internal sealed class ScopeCapture : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider? _scopes;

    public ConcurrentQueue<(string Message, IReadOnlyDictionary<string, object?> Scope)> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new CaptureLogger(this);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    private sealed class CaptureLogger(ScopeCapture owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => owner._scopes?.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var pairs = new Dictionary<string, object?>(StringComparer.Ordinal);
            owner._scopes?.ForEachScope(
                static (scope, bag) =>
                {
                    if (scope is IEnumerable<KeyValuePair<string, object?>> scoped)
                    {
                        foreach (var (key, value) in scoped)
                        {
                            bag[key] = value;
                        }
                    }
                },
                pairs);
            owner.Entries.Enqueue((formatter(state, exception), pairs));
        }
    }
}

/// <summary>SG-13: the correlation is in the <c>ILogger</c> scope of a handler's logs and of a direct publish's send.</summary>
public class CorrelationScopeTests
{
    // ILogger.Log directly: the extension methods trip the LoggerMessage analyzer, and a test has no use for generated delegates.
    private static void Say(ILogger logger, string text) =>
        logger.Log(LogLevel.Information, new EventId(1), text, null, static (state, _) => state);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_handler_logs_inside_a_scope_with_the_message_and_correlation_ids()
    {
        using var capture = new ScopeCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(
            shared,
            messaging => messaging.UseHost(host => host.RunRelay = false),
            services: s => s.AddLogging(b => b.AddProvider(capture)));
        var handlerLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("handler");
        shared.Probe.Script = (_, _, _) =>
        {
            Say(handlerLog, "inside the handler");
            return default;
        };
        await app.StartAsync(Ct);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));
            await scope.ServiceProvider.GetRequiredService<IDirectPublisher>().PublishAsync(
                new ShipmentBooked(Guid.NewGuid(), "post"),
                new StageOptions { MessageId = "msg-1", CorrelationId = "corr-1" },
                Ct);
        }

        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        await app.StopAsync(Ct);

        var entry = Assert.Single(capture.Entries, e => e.Message == "inside the handler");
        Assert.Equal("msg-1", entry.Scope["MessageId"]);
        Assert.Equal("corr-1", entry.Scope["CorrelationId"]);
        Assert.Equal("shipping-consumer", entry.Scope["Consumer"]);
    }

    [Fact]
    public async Task The_scope_ends_with_the_handler()
    {
        using var capture = new ScopeCapture();
        await using var shared = new SharedInfrastructure();
        await using var app = HostedApp.Create(
            shared,
            messaging => messaging.UseHost(host => host.RunRelay = false),
            services: s => s.AddLogging(b => b.AddProvider(capture)));
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("handler");
        await app.StartAsync(Ct);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(CallerContext.System("test"));
            await scope.ServiceProvider.GetRequiredService<IDirectPublisher>().PublishAsync(new ShipmentBooked(Guid.NewGuid(), "post"), ct: Ct);
        }

        await shared.WithClockAsync(shared.Probe.WaitForEnteredAsync(1, Ct));
        await app.StopAsync(Ct);
        Say(log, "after the handler");

        var entry = Assert.Single(capture.Entries, e => e.Message == "after the handler");
        Assert.DoesNotContain("CorrelationId", entry.Scope.Keys);
    }

    [Fact]
    public async Task A_direct_publish_sends_inside_a_scope_with_the_message_and_correlation_ids()
    {
        using var capture = new ScopeCapture();
        await using var app = OutboxApp.Create(services: s => s.AddLogging(b => b.AddProvider(capture)));
        var transportLog = app.Provider.GetRequiredService<ILoggerFactory>().CreateLogger("transport");
        app.Transport.BeforeSend = _ =>
        {
            Say(transportLog, "sending");
            return null;
        };
        await app.ListenAsync("shipping");

        await app.Services.GetRequiredService<IDirectPublisher>().PublishAsync(
            new OrderShipped(Guid.NewGuid(), "post"),
            new StageOptions { MessageId = "msg-9", CorrelationId = "corr-9" },
            Ct);

        var entry = Assert.Single(capture.Entries, e => e.Message == "sending");
        Assert.Equal("msg-9", entry.Scope["MessageId"]);
        Assert.Equal("corr-9", entry.Scope["CorrelationId"]);
    }
}
