using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Infrastructure;

/// <summary>A generated route for one event type. Not for direct use.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class EventRoute
{
    internal EventRoute(RouteDescriptor descriptor, Type eventType)
    {
        Descriptor = descriptor;
        EventType = eventType;
    }

    /// <summary>The static facts about the route.</summary>
    public RouteDescriptor Descriptor { get; }

    internal Type EventType { get; }

    internal abstract ValueTask PublishBoxedAsync(object evt, DispatchScope scope, CancellationToken ct);
}

/// <summary>Runs every handler of one event type through the route's publish strategy.</summary>
/// <typeparam name="TEvent">The event type.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class EventRoute<TEvent> : EventRoute
    where TEvent : IEvent
{
    private readonly PublishStrategy? _strategy;

    /// <summary>Creates the route. Called by generated code.</summary>
    /// <param name="id">The route ID.</param>
    /// <param name="strategy">The strategy chosen with <see cref="PublishStrategyAttribute"/>, or <see langword="null"/> for the default.</param>
    /// <param name="access">The access level.</param>
    /// <param name="policy">The policy to evaluate, or <see langword="null"/>.</param>
    /// <param name="callers">The caller kinds allowed on a protected route.</param>
    /// <param name="pipeline">The stages of a dispatch, as in <see cref="RouteDescriptor.Pipeline"/>.</param>
    protected EventRoute(string id, PublishStrategy? strategy, AccessLevel access, string? policy, CallerKinds callers, IReadOnlyList<string>? pipeline = null)
        : base(new RouteDescriptor(id, RouteKind.Event, access, policy, callers, pipeline: pipeline), typeof(TEvent))
    {
        _strategy = strategy;
    }

    /// <summary>How many handlers receive the event.</summary>
    protected abstract int HandlerCount { get; }

    /// <summary>Runs handler <paramref name="index"/>. Handlers are ordered by full type name.</summary>
    /// <param name="index">The handler index.</param>
    /// <param name="evt">The event.</param>
    /// <param name="services">The scope the handler resolves from.</param>
    /// <param name="ct">Cancellation.</param>
    protected abstract ValueTask InvokeHandlerAsync(int index, TEvent evt, IServiceProvider services, CancellationToken ct);

    internal override ValueTask PublishBoxedAsync(object evt, DispatchScope scope, CancellationToken ct) =>
        PublishAsync((TEvent)evt, scope, ct);

    internal async ValueTask PublishAsync(TEvent evt, DispatchScope scope, CancellationToken ct)
    {
        var observation = scope.Telemetry.Begin(Descriptor);
        var outcomeTag = Outcomes.Error;
        try
        {
            await RunGuardedAsync(evt, scope, ct).ConfigureAwait(false);
            outcomeTag = Outcomes.Success;
        }
        catch (DispatchFailedException ex)
        {
            outcomeTag = Outcomes.For(ex.Kind);
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcomeTag = Outcomes.Cancelled;
            throw;
        }
        finally
        {
            scope.Telemetry.End(observation, Descriptor, outcomeTag);
        }
    }

    private async ValueTask RunGuardedAsync(TEvent evt, DispatchScope scope, CancellationToken ct)
    {
        var rejected = await Gate.CheckAsync(Descriptor, scope, ct).ConfigureAwait(false);
        if (rejected is { } failure)
        {
            throw failure.ToException();
        }

        scope.EnterDispatch();
        try
        {
            await RunHandlersAsync(evt, scope, ct).ConfigureAwait(false);
        }
        finally
        {
            scope.ExitDispatch();
        }
    }

    private ValueTask RunHandlersAsync(TEvent evt, DispatchScope scope, CancellationToken ct) =>
        (_strategy ?? scope.Options.DefaultPublishStrategy) == PublishStrategy.Parallel
            ? RunParallelAsync(evt, scope, ct)
            : RunSequentialAsync(evt, scope, ct);

    private async ValueTask RunSequentialAsync(TEvent evt, DispatchScope scope, CancellationToken ct)
    {
        for (var i = 0; i < HandlerCount; i++)
        {
            await InvokeHandlerAsync(i, evt, scope.Services, ct).ConfigureAwait(false);
        }
    }

    private async ValueTask RunParallelAsync(TEvent evt, DispatchScope scope, CancellationToken ct)
    {
        var scopeFactory = scope.Services.GetRequiredService<IServiceScopeFactory>();
        var caller = scope.Accessor.Current;
        var depth = scope.Depth;

        var tasks = new Task[HandlerCount];
        for (var i = 0; i < tasks.Length; i++)
        {
            tasks[i] = RunInChildScopeAsync(i, evt, scopeFactory, caller, depth, ct);
        }

        var all = Task.WhenAll(tasks);
        try
        {
            await all.ConfigureAwait(false);
        }
        catch (Exception) when (all.IsFaulted)
        {
            // Await surfaces only the first failure; the task keeps all of them.
            throw all.Exception!;
        }
    }

    private async Task RunInChildScopeAsync(int index, TEvent evt, IServiceScopeFactory scopeFactory, ICallerContext caller, int depth, CancellationToken ct)
    {
        // Handlers must not share a DI scope: scoped services such as DbContext are not thread-safe.
        var childScope = scopeFactory.CreateAsyncScope();
        await using (childScope.ConfigureAwait(false))
        {
            childScope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(caller);
            childScope.ServiceProvider.GetRequiredService<NestingDepthSeed>().Value = depth;
            await InvokeHandlerAsync(index, evt, childScope.ServiceProvider, ct).ConfigureAwait(false);
        }
    }
}
