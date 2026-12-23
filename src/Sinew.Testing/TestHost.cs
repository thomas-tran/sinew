using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Sinew.Testing;

/// <summary>
/// Runs the real pipeline (access, validation, behaviors, hooks) in memory. Each call gets its own DI scope and
/// caller, like a request, and every message dispatched through the host, including by handlers, is recorded.
/// </summary>
public sealed class TestHost : IAsyncDisposable
{
    private static readonly ICallerContext DefaultCaller = CallerContext.System("test");

    private readonly ServiceProvider _provider;
    private readonly List<IHostedService> _running = [];
    private bool _hostedServicesStarted;

    private TestHost(ServiceProvider provider, MessageLog messages)
    {
        _provider = provider;
        Messages = messages;
    }

    /// <summary>The messages dispatched so far.</summary>
    public MessageLog Messages { get; }

    /// <summary>The root service provider, for resolving fakes registered by the test.</summary>
    public IServiceProvider Services => _provider;

    /// <summary>Builds a host with <c>AddSinew()</c> and the given modules.</summary>
    /// <param name="modules">Registers the generated modules under test, for example <c>s => s.AddOrdersModule()</c>.</param>
    /// <param name="configure">Changes the Sinew options.</param>
    /// <param name="services">Registers fakes and other services, for example an <see cref="IAccessPolicyEvaluator"/>.</param>
    /// <returns>The started host.</returns>
    public static ValueTask<TestHost> StartAsync(
        Action<IServiceCollection> modules,
        Action<SinewOptions>? configure = null,
        Action<IServiceCollection>? services = null)
    {
        ArgumentNullException.ThrowIfNull(modules);

        var log = new MessageLog();
        var collection = new ServiceCollection().AddSinew(configure);
        modules(collection);
        services?.Invoke(collection);
        collection.AddSingleton(log);
        collection.AddScoped<IDispatcher>(sp => new RecordingDispatcher(ActivatorUtilities.CreateInstance<Dispatcher>(sp), log));

        return new(new TestHost(collection.BuildServiceProvider(validateScopes: true), log));
    }

    /// <summary>
    /// Starts the hosted services the test registered, in registration order, as an application host does: with <c>UseHost()</c> of
    /// Sinew.Messaging that is the outbox relay and the receivers. Nothing starts them unless this is called. Disposing the host stops them.
    /// </summary>
    /// <param name="ct">Cancels the start.</param>
    /// <returns>A task that completes when every service has started.</returns>
    /// <exception cref="InvalidOperationException">The hosted services were already started.</exception>
    public async Task StartHostedServicesAsync(CancellationToken ct = default)
    {
        if (_hostedServicesStarted)
        {
            throw new InvalidOperationException("The hosted services of this test host were already started.");
        }

        _hostedServicesStarted = true;
        var services = _provider.GetServices<IHostedService>().ToArray();
        foreach (var service in services.OfType<IHostedLifecycleService>())
        {
            await service.StartingAsync(ct).ConfigureAwait(false);
        }

        foreach (var service in services)
        {
            await service.StartAsync(ct).ConfigureAwait(false);
            _running.Add(service);
        }

        foreach (var service in services.OfType<IHostedLifecycleService>())
        {
            await service.StartedAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Dispatches a command with a result. Throws <see cref="DispatchFailedException"/> for an expected failure.</summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="command">The command.</param>
    /// <param name="caller">The caller. Defaults to a system caller named <c>test</c>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The handler result.</returns>
    public ValueTask<TResult> SendAsync<TResult>(ICommand<TResult> command, ICallerContext? caller = null, CancellationToken ct = default) =>
        InScopeAsync(caller, dispatcher => dispatcher.SendAsync(command, ct));

    /// <summary>Dispatches a command without a result.</summary>
    /// <param name="command">The command.</param>
    /// <param name="caller">The caller. Defaults to a system caller named <c>test</c>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task that completes when the handler does.</returns>
    public async ValueTask SendAsync(ICommand command, ICallerContext? caller = null, CancellationToken ct = default) =>
        await InScopeAsync(caller, async dispatcher =>
        {
            await dispatcher.SendAsync(command, ct).ConfigureAwait(false);
            return default(Unit);
        }).ConfigureAwait(false);

    /// <summary>Dispatches a query.</summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="query">The query.</param>
    /// <param name="caller">The caller. Defaults to a system caller named <c>test</c>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The handler result.</returns>
    public ValueTask<TResult> SendAsync<TResult>(IQuery<TResult> query, ICallerContext? caller = null, CancellationToken ct = default) =>
        InScopeAsync(caller, dispatcher => dispatcher.SendAsync(query, ct));

    /// <summary>Dispatches a command with a result and returns expected failures as a value.</summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="command">The command.</param>
    /// <param name="caller">The caller. Defaults to a system caller named <c>test</c>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The value or the failure.</returns>
    public ValueTask<DispatchResult<TResult>> TrySendAsync<TResult>(ICommand<TResult> command, ICallerContext? caller = null, CancellationToken ct = default) =>
        InScopeAsync(caller, dispatcher => dispatcher.TrySendAsync(command, ct));

    /// <summary>Dispatches a command without a result and returns expected failures as a value.</summary>
    /// <param name="command">The command.</param>
    /// <param name="caller">The caller. Defaults to a system caller named <c>test</c>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success or the failure.</returns>
    public ValueTask<DispatchResult<Unit>> TrySendAsync(ICommand command, ICallerContext? caller = null, CancellationToken ct = default) =>
        InScopeAsync(caller, dispatcher => dispatcher.TrySendAsync(command, ct));

    /// <summary>Dispatches a query and returns expected failures as a value.</summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="query">The query.</param>
    /// <param name="caller">The caller. Defaults to a system caller named <c>test</c>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The value or the failure.</returns>
    public ValueTask<DispatchResult<TResult>> TrySendAsync<TResult>(IQuery<TResult> query, ICallerContext? caller = null, CancellationToken ct = default) =>
        InScopeAsync(caller, dispatcher => dispatcher.TrySendAsync(query, ct));

    /// <summary>Dispatches a stream query. The scope and caller live until the stream is fully read or disposed.</summary>
    /// <typeparam name="TItem">The item type.</typeparam>
    /// <param name="query">The stream query.</param>
    /// <param name="caller">The caller. Defaults to a system caller named <c>test</c>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The items. Failures surface from the first <c>MoveNextAsync</c> as <see cref="DispatchFailedException"/>.</returns>
    public async IAsyncEnumerable<TItem> StreamAsync<TItem>(
        IStreamQuery<TItem> query,
        ICallerContext? caller = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var scope = _provider.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(caller ?? DefaultCaller);
            var dispatcher = scope.ServiceProvider.GetRequiredService<IDispatcher>();
            await foreach (var item in dispatcher.StreamAsync(query, ct).WithCancellation(ct).ConfigureAwait(false))
            {
                yield return item;
            }
        }
    }

    /// <summary>Publishes an event to its handlers.</summary>
    /// <typeparam name="TEvent">The event type.</typeparam>
    /// <param name="evt">The event.</param>
    /// <param name="caller">The caller. Defaults to a system caller named <c>test</c>.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task that completes when the handlers have run.</returns>
    public async ValueTask PublishAsync<TEvent>(TEvent evt, ICallerContext? caller = null, CancellationToken ct = default)
        where TEvent : IEvent =>
        await InScopeAsync(caller, async dispatcher =>
        {
            await dispatcher.PublishAsync(evt, ct).ConfigureAwait(false);
            return default(Unit);
        }).ConfigureAwait(false);

    /// <summary>Stops the hosted services that were started, last first, and disposes the services. A service that fails to stop does not keep the others running; its failure is thrown at the end.</summary>
    /// <returns>A task that completes when everything has stopped.</returns>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopHostedServicesAsync().ConfigureAwait(false);
        }
        finally
        {
            await _provider.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task StopHostedServicesAsync()
    {
        IHostedService[] services = [.. Enumerable.Reverse(_running)];
        _running.Clear();
        var lifecycles = services.OfType<IHostedLifecycleService>().ToArray();
        IEnumerable<Func<Task>> steps =
        [
            .. lifecycles.Select(s => (Func<Task>)(() => s.StoppingAsync(CancellationToken.None))),
            .. services.Select(s => (Func<Task>)(() => s.StopAsync(CancellationToken.None))),
            .. lifecycles.Select(s => (Func<Task>)(() => s.StoppedAsync(CancellationToken.None))),
        ];

        var failures = new List<Exception>();
        foreach (var step in steps)
        {
            try
            {
                await step().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        }

        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Throw(failures[0]);
        }

        if (failures.Count > 1)
        {
            throw new AggregateException("Several hosted services failed to stop.", failures);
        }
    }

    private async ValueTask<T> InScopeAsync<T>(ICallerContext? caller, Func<IDispatcher, ValueTask<T>> dispatch)
    {
        var scope = _provider.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(caller ?? DefaultCaller);
            return await dispatch(scope.ServiceProvider.GetRequiredService<IDispatcher>()).ConfigureAwait(false);
        }
    }
}
