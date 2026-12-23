using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Sinew.Tests.Shop;

namespace Sinew.Tests.Support;

/// <summary>A real container with the test module, one scope and one caller. Tests drive the real pipeline; nothing is mocked.</summary>
internal sealed class Harness : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;

    private Harness(ServiceProvider provider, ICallerContext? caller)
    {
        _provider = provider;
        _scope = provider.CreateAsyncScope();
        if (caller is not null)
        {
            _scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(caller);
        }
    }

    /// <summary>The start time of <see cref="FakeTimeProvider"/>, so tests can build deadlines relative to it.</summary>
    public static DateTimeOffset Epoch { get; } = new FakeTimeProvider().GetUtcNow();

    public CallLog Log => _provider.GetRequiredService<CallLog>();

    public FakeTimeProvider Time => _provider.GetRequiredService<FakeTimeProvider>();

    public CapturingLoggerFactory Logs => _provider.GetRequiredService<CapturingLoggerFactory>();

    public IServiceProvider Services => _scope.ServiceProvider;

    public IDispatcher Dispatcher => _scope.ServiceProvider.GetRequiredService<IDispatcher>();

    public static Harness Create(
        ICallerContext? caller = null,
        Action<SinewOptions>? options = null,
        Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<CallLog>()
            .AddSingleton<FakeTimeProvider>()
            .AddSingleton<TimeProvider>(sp => sp.GetRequiredService<FakeTimeProvider>())
            .AddSingleton<CapturingLoggerFactory>()
            .AddSingleton<ILoggerFactory>(sp => sp.GetRequiredService<CapturingLoggerFactory>())
            .AddSinew(options)
            .AddTestsModule();
        configure?.Invoke(services);

        return new Harness(services.BuildServiceProvider(validateScopes: true), caller ?? TestCallers.System());
    }

    public static Harness WithoutCaller(Action<SinewOptions>? options = null) =>
        new(BuildWithoutCaller(options), caller: null);

    public ValueTask<T> Send<T>(ICommand<T> command) => Dispatcher.SendAsync(command, TestContext.Current.CancellationToken);

    public ValueTask Send(ICommand command) => Dispatcher.SendAsync(command, TestContext.Current.CancellationToken);

    public ValueTask<T> Send<T>(IQuery<T> query) => Dispatcher.SendAsync(query, TestContext.Current.CancellationToken);

    public ValueTask<DispatchResult<T>> TrySend<T>(ICommand<T> command) => Dispatcher.TrySendAsync(command, TestContext.Current.CancellationToken);

    public ValueTask<DispatchResult<Unit>> TrySend(ICommand command) => Dispatcher.TrySendAsync(command, TestContext.Current.CancellationToken);

    public ValueTask<DispatchResult<T>> TrySend<T>(IQuery<T> query) => Dispatcher.TrySendAsync(query, TestContext.Current.CancellationToken);

    public ValueTask Publish<TEvent>(TEvent evt)
        where TEvent : IEvent =>
        Dispatcher.PublishAsync(evt, TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }

    private static ServiceProvider BuildWithoutCaller(Action<SinewOptions>? options) =>
        new ServiceCollection()
            .AddSingleton<CallLog>()
            .AddSinew(options)
            .AddTestsModule()
            .BuildServiceProvider(validateScopes: true);
}

internal static class TestCallers
{
    public static ICallerContext System() => CallerContext.System("test");

    public static ICallerContext User(string id = "user-1", DateTimeOffset? deadline = null) =>
        CallerContext.Create(CallerKind.User, "test", userId: id, deadline: deadline);

    public static ICallerContext Service(string id = "service-1") =>
        CallerContext.Create(CallerKind.Service, "test", serviceId: id);

    public static ICallerContext Workload(string id = "workload-1") =>
        CallerContext.Create(CallerKind.Workload, "test", serviceId: id);

    public static ICallerContext Device(string id = "device-1") =>
        CallerContext.Create(CallerKind.Device, "test", serviceId: id);
}

/// <summary>Allows exactly the policies it is given; everything else is denied with the policy name as the reason.</summary>
internal sealed class FakePolicyEvaluator(params string[] allowed) : IAccessPolicyEvaluator
{
    public ValueTask<AccessDecision> EvaluateAsync(string policy, ICallerContext caller, CancellationToken ct) =>
        new(Array.IndexOf(allowed, policy) >= 0 ? AccessDecision.Allow : AccessDecision.Deny("policy-" + policy));
}

internal sealed class CapturingLoggerFactory : ILoggerFactory
{
    private readonly List<(LogLevel Level, string Message, Exception? Exception, string Category, int EventId)> _entries = [];
    private readonly object _gate = new();

    public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception, string Category, int EventId)> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    private sealed class Logger(CapturingLoggerFactory owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull =>
            null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (owner._gate)
            {
                owner._entries.Add((logLevel, formatter(state, exception), exception, category, eventId.Id));
            }
        }
    }
}
