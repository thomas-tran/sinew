using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sinew.Infrastructure;

namespace Sinew;

/// <summary>Finds the generated route for a message and runs it. One per DI scope.</summary>
internal sealed class Dispatcher : IDispatcher
{
    private readonly RouteTable _routes;
    private readonly DispatchScope _scope;

    public Dispatcher(
        IServiceProvider services,
        RouteTable routes,
        ICallerContextAccessor accessor,
        SinewOptions options,
        TimeProvider time,
        SinewTelemetry telemetry,
        NestingDepthSeed depthSeed)
    {
        _routes = routes;
        _scope = new DispatchScope(
            services,
            accessor,
            options,
            time,
            telemetry,
            services.GetService<IAccessPolicyEvaluator>(),
            services.GetService<ILoggerFactory>()?.CreateLogger("Sinew") ?? NullLogger.Instance,
            depthSeed.Value);
    }

    public ValueTask<TResult> SendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default) =>
        SendCoreAsync<TResult>(command, ct);

    public ValueTask SendAsync(ICommand command, CancellationToken ct = default) =>
        DiscardResult(SendCoreAsync<Unit>(command, ct));

    public ValueTask<TResult> SendAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default) =>
        SendCoreAsync<TResult>(query, ct);

    public ValueTask<DispatchResult<TResult>> TrySendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default) =>
        TrySendCoreAsync<TResult>(command, ct);

    public ValueTask<DispatchResult<Unit>> TrySendAsync(ICommand command, CancellationToken ct = default) =>
        TrySendCoreAsync<Unit>(command, ct);

    public ValueTask<DispatchResult<TResult>> TrySendAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default) =>
        TrySendCoreAsync<TResult>(query, ct);

    public IAsyncEnumerable<TItem> StreamAsync<TItem>(IStreamQuery<TItem> query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var type = query.GetType();
        return _routes.FindRoute(type) is IStreamRouteInvoker<TItem> route
            ? route.Stream(query, _scope, ct)
            : UnroutedStream<TItem>(type);
    }

    // Lazy like a routed stream: the failure surfaces from the first MoveNextAsync, not from the call.
    private async IAsyncEnumerable<TItem> UnroutedStream<TItem>(Type messageType)
    {
        _scope.Telemetry.RecordNotFound(messageType.FullName ?? messageType.Name);
        throw NoRoute(messageType).ToException();
#pragma warning disable CS0162 // An iterator needs a yield to be an iterator; this stream has no items.
        yield break;
#pragma warning restore CS0162
    }

    public ValueTask PublishAsync<TEvent>(TEvent evt, CancellationToken ct = default)
        where TEvent : IEvent
    {
        if (evt is null)
        {
            throw new ArgumentNullException(nameof(evt));
        }

        var routes = _routes.FindEventRoutes(evt.GetType());
        return routes.Length switch
        {
            0 => PublishToNobody(),
            1 => PublishToAsync(routes[0], evt, ct),
            _ => PublishToAllAsync(routes, evt, ct),
        };
    }

    // An event nobody handles is valid, but publishing without a caller is a bug in the publisher and must not depend on who listens.
    private ValueTask PublishToNobody() =>
        Gate.RequireCaller(_scope) is { } failure ? ValueTask.FromException(failure.ToException()) : default;

    private ValueTask PublishToAsync<TEvent>(EventRoute route, TEvent evt, CancellationToken ct)
        where TEvent : IEvent =>
        route is EventRoute<TEvent> typed ? typed.PublishAsync(evt, _scope, ct) : route.PublishBoxedAsync(evt, _scope, ct);

    private async ValueTask PublishToAllAsync<TEvent>(EventRoute[] routes, TEvent evt, CancellationToken ct)
        where TEvent : IEvent
    {
        foreach (var route in routes)
        {
            await PublishToAsync(route, evt, ct).ConfigureAwait(false);
        }
    }

    private ValueTask<TResult> SendCoreAsync<TResult>(IMessage message, CancellationToken ct)
    {
        var run = RunAsync<TResult>(message, ct);
        return run.IsCompletedSuccessfully ? ToValue(run.Result) : UnwrapAsync(run);
    }

    private ValueTask<DispatchResult<TResult>> TrySendCoreAsync<TResult>(IMessage message, CancellationToken ct)
    {
        var run = RunAsync<TResult>(message, ct);
        return run.IsCompletedSuccessfully ? new(run.Result.ToResult()) : ToResultAsync(run, message, ct);
    }

    private static ValueTask<TResult> ToValue<TResult>(Outcome<TResult> outcome) =>
        outcome.Failure is { } failure ? ValueTask.FromException<TResult>(failure.ToException()) : new(outcome.Value!);

    private static async ValueTask<TResult> UnwrapAsync<TResult>(ValueTask<Outcome<TResult>> run) =>
        (await run.ConfigureAwait(false)).Unwrap();

    private async ValueTask<DispatchResult<TResult>> ToResultAsync<TResult>(ValueTask<Outcome<TResult>> run, IMessage message, CancellationToken ct)
    {
        try
        {
            return (await run.ConfigureAwait(false)).ToResult();
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            _scope.ReportUnhandledException(message.GetType().FullName ?? message.GetType().Name, ex);
            return Outcome<TResult>.Fail(new Failure(FailureKind.Error, "unhandled-exception", "The handler failed unexpectedly.")).ToResult();
        }
    }

    private ValueTask<Outcome<TResult>> RunAsync<TResult>(IMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        var type = message.GetType();
        if (_routes.FindRoute(type) is IRouteInvoker<TResult> route)
        {
            return route.RunAsync(message, _scope, ct);
        }

        return Unrouted<TResult>(type);
    }

    // Kept out of the hot method so its frame holds only what a routed dispatch needs.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask<Outcome<TResult>> Unrouted<TResult>(Type messageType)
    {
        _scope.Telemetry.RecordNotFound(messageType.FullName ?? messageType.Name);
        return new(Outcome<TResult>.Fail(NoRoute(messageType)));
    }

    private static Failure NoRoute(Type messageType) => new(
        FailureKind.NotFound,
        "route-not-found",
        $"No route handles {messageType}. Add a handler for it and call the module registration (for example AddOrdersModule()) after AddSinew().");

    private static ValueTask DiscardResult(ValueTask<Unit> task) =>
        task.IsCompletedSuccessfully ? default : new ValueTask(task.AsTask());
}
